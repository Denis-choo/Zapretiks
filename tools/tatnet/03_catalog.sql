-- The server owns public identifiers, authorship, timestamps and moderation flags.
create or replace function zap.valid_solution(doc jsonb) returns boolean
language plpgsql immutable set search_path = '' as $$
declare k text; v text; cnt int:=0; rowval jsonb;
begin
    if jsonb_typeof(doc) is distinct from 'object' or octet_length(doc::text)>524288
       or coalesce(doc->>'id','') !~ '^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$'
       or coalesce(doc->>'category','') not in ('games','services')
       or coalesce(doc->'schemaVersion','1')<>'1' or doc ? 'reportUrl'
       or coalesce(doc->'isDemo','false')<>'false' or coalesce(doc->'isVerified','false')<>'false'
       or not zap.image_ok(doc->>'coverImage') then return false; end if;
    foreach k in array array['name','description','version','compatibilityNotes'] loop
        v:=btrim(coalesce(doc->>k,''));
        if (k<>'compatibilityNotes' and v='') or v ~ '[[:cntrl:]]' and
            (k not in ('description','compatibilityNotes') or translate(v,E'\n\r\t','') ~ '[[:cntrl:]]') or
            length(v)>(case k when 'name' then 100 when 'version' then 40 when 'description' then 2000 else 1500 end)
        then return false; end if;
    end loop;
    foreach k in array array['includeDomains','excludeDomains','includeNetworks','excludeNetworks','compatibleStrategies'] loop
        if not (doc ? k) then continue; end if;
        if jsonb_typeof(doc->k)<>'array' or jsonb_array_length(doc->k)>
            (case when k='compatibleStrategies' then 40 else 512 end) then return false; end if;
        for rowval in select value from jsonb_array_elements(doc->k) loop
            if jsonb_typeof(rowval)<>'string' then return false; end if;
            v:=rowval#>>'{}';
            if k='compatibleStrategies' then
                if length(v)>100 or v !~* '^general[a-z0-9._ ()-]*\.bat$' then return false; end if;
            elsif k in ('includeDomains','excludeDomains') then
                if length(v)>253 or v ~ '\.[0-9]+$' or
                    v !~* '^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$'
                then return false; end if;
                cnt:=cnt+1;
            else
                if length(v)>50 or v !~ '^[0-9A-Fa-f:.]+(/[0-9]{1,3})?$'
                   or (position(':' in v)=0 and v !~ '^([0-9]{1,3}\.){3}[0-9]{1,3}(/[0-9]{1,2})?$')
                   or not pg_input_is_valid(v,'inet') then return false; end if;
                if k='includeNetworks' and v::inet='203.0.113.113'::inet then return false; end if;
                cnt:=cnt+1;
            end if;
        end loop;
    end loop;
    return cnt>0;
end $$;

create or replace function zap.check_size() returns void
language plpgsql set search_path = '' as $$
begin
    if (select count(*)>256 or coalesce(sum(octet_length(published::text)) filter(where removed_at is null),0)>8200000
        or coalesce(sum(octet_length(draft::text)+coalesce(octet_length(published::text),0)),0)>24000000
        from zap.solutions) then
        raise exception using errcode='ZP001', message='Catalog full';
    end if;
end $$;

create or replace function zap.submit(m zap.members, doc jsonb) returns jsonb
language plpgsql set search_path = '' as $$
declare
    prev zap.solutions;
    local_key text:=doc->>'id';
    remote_key text;
    rev uuid:=gen_random_uuid();
    data jsonb;
begin
    if not zap.valid_solution(doc) then return zap.fail(400,'Проверьте поля и списки решения.'); end if;
    perform 1 from zap.settings for update;
    select * into prev from zap.solutions where member_id=m.id and lower(local_id)=lower(local_key) for update;
    if prev.removed_at is not null then return zap.fail(400,'Решение снято администратором.'); end if;
    remote_key:=coalesce(prev.public_id,'community-'||replace(gen_random_uuid()::text,'-',''));
    data:=jsonb_build_object('id',remote_key,'schemaVersion',1,'name',btrim(doc->>'name'),
        'description',btrim(doc->>'description'),'author',m.nickname,'version',btrim(doc->>'version'),
        'source','Каталог сообщества','category',doc->>'category','updatedAt',current_date,
        'isVerified',false,'isDemo',false,'includeDomains',coalesce(doc->'includeDomains','[]'),
        'excludeDomains',coalesce(doc->'excludeDomains','[]'),'includeNetworks',coalesce(doc->'includeNetworks','[]'),
        'excludeNetworks',coalesce(doc->'excludeNetworks','[]'),'compatibleStrategies',coalesce(doc->'compatibleStrategies','[]'),
        'compatibilityNotes',coalesce(doc->>'compatibilityNotes',''));
    if doc->>'coverImage' is not null then data:=data||jsonb_build_object('coverImage',doc->>'coverImage'); end if;
    if prev.status <> 'pending' and (prev.draft-'updatedAt')=(data-'updatedAt') then
        return zap.reply(200,jsonb_build_object('id',prev.revision,'status',prev.status));
    end if;
    -- A retried, unchanged revision consumes no publication slot.
    if not zap.take_slot('publish:'||m.id::text,3,interval '1 minute') then return zap.reply(429); end if;
    insert into zap.solutions(public_id,member_id,local_id,revision,status,draft,published,published_at)
    values(remote_key,m.id,local_key,rev,'approved',data,data,now())
    on conflict(public_id) do update set revision=excluded.revision,status=excluded.status,
        draft=excluded.draft,reason=null,published=excluded.published,published_at=excluded.published_at;
    perform zap.check_size();
    return zap.reply(201,jsonb_build_object('id',rev,'status','approved'));
end $$;

create or replace function zap.public_catalog(route text) returns jsonb
language plpgsql stable set search_path = '' as $$
declare items jsonb;
begin
    if route='api/catalog/snapshot' then
        return zap.reply(200,jsonb_build_object('solutions',zap.public_catalog('api/solutions')->'body',
                                              'metadata',zap.public_catalog('api/catalog/metadata')->'body'));
    elsif route='api/solutions' then
        select jsonb_agg(s.published order by s.created_at,s.public_id) into items
        from zap.solutions s where s.published is not null and s.removed_at is null;
    elsif route='api/catalog/metadata' then
        select jsonb_agg(jsonb_build_object('id',s.public_id,'authorId',s.member_id,
            'author',coalesce(m.nickname,s.published->>'author'),'isProjectAuthor',coalesce(m.is_owner,false),
            'publishedAt',s.published_at,'rating',r.average,'ratingCount',coalesce(r.n,0)) order by s.created_at,s.public_id)
        into items from zap.solutions s left join zap.members m on m.id=s.member_id
        left join (select public_id,avg(value) average,count(*) n from zap.ratings group by public_id) r using(public_id)
        where s.published is not null and s.removed_at is null;
    elsif route ~ '^api/people/[0-9a-f-]{36}$' then
        select jsonb_build_object('id',m.id,'nickname',m.nickname,'avatar',m.avatar,'isProjectAuthor',m.is_owner)
        into items from zap.members m where m.id::text=split_part(route,'/',3);
        if items is null then return zap.reply(404); end if;
    else return zap.reply(404);
    end if;
    return zap.reply(200,coalesce(items,'[]'));
end $$;

create or replace function zap.manage(m zap.members, verb text, route text, data jsonb)
returns jsonb language plpgsql set search_path = '' as $$
declare items jsonb; s zap.solutions; target text; note text; score int;
begin
    if route='api/submissions' and verb='POST' then return zap.submit(m,data);
    elsif route in ('api/submissions','api/account/solutions') and verb='GET' then
        select jsonb_agg(case when route='api/submissions' then
          jsonb_build_object('localId',local_id,'id',revision,'name',draft->>'name',
              'status',case when removed_at is null then status else 'rejected' end,
              'rejectionReason',case when removed_at is null then reason else 'Решение снято администратором.' end)
          else jsonb_build_object('localId',local_id,'status',case when removed_at is null then status else 'removed' end,
              'rejectionReason',reason,'solution',draft) end order by created_at) into items
          from zap.solutions where member_id=m.id;
        return zap.reply(200,coalesce(items,'[]'));
    elsif route ~ '^api/solutions/community-[a-f0-9]{32}/rating$' and verb='PUT' then
        if coalesce(data->>'value','') !~ '^[1-5]$' then return zap.fail(400,'Оценка должна быть от 1 до 5.'); end if;
        score:=(data->>'value')::int;
        select * into s from zap.solutions where public_id=split_part(route,'/',3) and published is not null and removed_at is null for update;
        if not found then return zap.reply(404); end if;
        if s.member_id=m.id then return zap.fail(400,'Оценивать можно решения других авторов.'); end if;
        insert into zap.ratings values(s.public_id,m.id,score)
        on conflict(public_id,voter) do update set value=excluded.value;
        return zap.reply(204);
    end if;
    if not m.is_owner then return zap.reply(403); end if;
    if route='api/moderation/queue' and verb='GET' then
        select jsonb_agg(jsonb_build_object('id',revision,'solution',draft) order by created_at)
        into items from zap.solutions where removed_at is null and status='pending';
        return zap.reply(200,coalesce(items,'[]'));
    end if;
    perform 1 from zap.settings for update;
    if route ~ '^api/moderation/submissions/[0-9a-f-]{36}/(approve|reject)$' and verb='POST' then
        select * into s from zap.solutions where revision::text=split_part(route,'/',4) and removed_at is null for update;
        if not found then return zap.reply(404); end if;
        target:=case when split_part(route,'/',5)='approve' then 'approved' else 'rejected' end;
        if s.status=target then return zap.reply(204); end if;
        if s.status<>'pending' then return zap.reply(409); end if;
        note:=nullif(btrim(data->>'reason'),'');
        if length(note)>500 or note ~ '[[:cntrl:]]' then return zap.fail(400,'Проверьте пояснение к отказу.'); end if;
        update zap.solutions set status=target, reason=case when target='rejected' then note end,
            published=case when target='approved' then draft else published end,
            published_at=case when target='approved' then now() else published_at end
            where revision=s.revision;
        perform zap.check_size();
        return zap.reply(204);
    elsif route ~ '^api/moderation/solutions/community-[a-f0-9]{32}$' and verb='DELETE' then
        update zap.solutions set removed_at=coalesce(removed_at,now()) where public_id=split_part(route,'/',4) and published is not null;
        if not found then return zap.reply(404); end if;
        return zap.reply(204);
    end if;
    return zap.reply(404);
end $$;

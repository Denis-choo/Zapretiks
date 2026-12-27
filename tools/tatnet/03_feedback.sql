-- Repeatable upgrade from 0.3. Keep the old snapshot available for existing clients.
alter table zap.solutions add column if not exists first_publication timestamptz;
alter table zap.solutions add column if not exists rules_id uuid not null default gen_random_uuid();
update zap.solutions set first_publication=published_at where first_publication is null and published is not null;

create or replace function zap.track_publication() returns trigger
language plpgsql set search_path = '' as $$
begin
    if new.published is not null then
        new.first_publication:=coalesce(new.first_publication,new.published_at,now());
        -- Keep evidence when only the presentation changes. Pending drafts never change the public revision.
        if tg_op='UPDATE' and old.published is not null and exists (
            select from unnest(array['includeDomains','excludeDomains','includeNetworks','excludeNetworks','compatibleStrategies']) k
            where new.published->k is distinct from old.published->k
        ) then new.rules_id:=gen_random_uuid(); end if;
    end if;
    return new;
end $$;
drop trigger if exists track_publication on zap.solutions;
create trigger track_publication before insert or update of published on zap.solutions
for each row execute function zap.track_publication();

create table if not exists zap.votes (
    public_id text not null references zap.solutions,
    rules_id uuid not null,
    member_id uuid not null references zap.members,
    choice smallint not null check(choice in (-1,1)),
    primary key(public_id,rules_id,member_id)
);
create table if not exists zap.comments (
    id bigint generated always as identity primary key,
    public_id text not null references zap.solutions,
    member_id uuid not null references zap.members,
    parent_id bigint references zap.comments,
    message text check(length(message) between 1 and 1200),
    created_at timestamptz not null default clock_timestamp()
);
create index if not exists comments_thread on zap.comments(public_id,id desc);
alter table zap.votes enable row level security;
alter table zap.comments enable row level security;
revoke all on zap.votes,zap.comments from public,anon,authenticated;

create or replace function zap.feed() returns jsonb language sql stable set search_path = '' as $$
    select zap.reply(200,jsonb_build_object(
        'solutions',zap.public_catalog('api/solutions')->'body',
        'metadata',coalesce(jsonb_agg(jsonb_build_object(
            'id',s.public_id,'authorId',s.member_id,'author',coalesce(m.nickname,s.published->>'author'),
            'isProjectAuthor',coalesce(m.is_owner,false),'publishedAt',s.published_at,'createdAt',s.first_publication,
            'rulesId',s.rules_id,'likes',v.likes,'dislikes',v.dislikes,'ratingCount',v.likes+v.dislikes,'rating',null
        ) order by s.created_at,s.public_id),'[]')))
    from zap.solutions s left join zap.members m on m.id=s.member_id
    cross join lateral (select count(*) filter(where choice=1) likes,count(*) filter(where choice=-1) dislikes
        from zap.votes where public_id=s.public_id and rules_id=s.rules_id) v
    where s.published is not null and s.removed_at is null
$$;

create or replace function zap.discussion(m zap.members,verb text,route text,data jsonb)
returns jsonb language plpgsql set search_path = '' as $$
declare
    pub text:=split_part(route,'/',3);
    action text:=split_part(route,'/',4);
    item zap.solutions;
    c zap.comments;
    parent bigint:=(data->>'parentId')::bigint;
    msg text:=btrim(data->>'message',E' \t\n\r');
    vote int:=(data->>'choice')::int;
    before_id bigint:=(nullif(split_part(route,'/',5),''))::bigint;
    posts jsonb;
begin
    if verb='GET' then
        select * into item from zap.solutions where public_id=pub and published is not null and removed_at is null;
    else
        if m.id is null then return zap.reply(401); end if;
        select * into item from zap.solutions where public_id=pub and published is not null and removed_at is null for update;
    end if;
    if item.public_id is null then return zap.reply(404); end if;

    if action='comments' and verb='POST' and before_id is null then
        if msg is null or length(msg) not between 1 and 1200 or translate(msg,E'\t\n\r','') ~ '[[:cntrl:]]'
            then return zap.fail(400,'Введите от 1 до 1200 символов.'); end if;
        if parent is not null and not exists(select from zap.comments where id=parent and public_id=pub and message is not null)
            then return zap.fail(409,'Комментарий уже недоступен.'); end if;
        if not zap.take_slot('comment:'||m.id::text,5,interval '1 minute') then return zap.reply(429); end if;
        insert into zap.comments(public_id,member_id,parent_id,message) values(pub,m.id,parent,msg);
    elsif action='comments' and verb='DELETE' and before_id is not null then
        select * into c from zap.comments where id=before_id and public_id=pub;
        if c.id is null then return zap.reply(404); end if;
        if not m.is_owner and m.id<>c.member_id then return zap.reply(403); end if;
        update zap.comments set message=null where id=c.id;
        return zap.reply(204);
    elsif action='vote' and verb='PUT' and before_id is null then
        if item.member_id=m.id or vote is null or vote not in (-1,0,1) then return zap.reply(400); end if;
        if item.rules_id::text is distinct from data->>'rulesId' then
            return zap.fail(409,'Правила решения изменились. Обновите каталог.'); end if;
        if vote=0 then
            delete from zap.votes where public_id=pub and rules_id=item.rules_id and member_id=m.id;
        else
            insert into zap.votes values(pub,item.rules_id,m.id,vote)
            on conflict(public_id,rules_id,member_id) do update set choice=excluded.choice;
        end if;
    elsif action<>'comments' or verb<>'GET' then return zap.reply(404);
    end if;

    select coalesce(jsonb_agg(jsonb_build_object(
        'id',p.id,'authorId',p.member_id,'author',u.nickname,'isAuthor',p.member_id=item.member_id,
        'message',p.message,'createdAt',p.created_at,'parentId',p.parent_id,
        'replyTo',case when p.parent_id is null then null when parent_row.message is null then 'удалённый комментарий' else a.nickname end,
        'quote',left(parent_row.message,100)
    ) order by p.id desc),'[]') into posts
    from (select * from zap.comments where public_id=pub and message is not null
        and (before_id is null or id<before_id) order by id desc limit 51) p
    join zap.members u on u.id=p.member_id
    left join zap.comments parent_row on parent_row.id=p.parent_id and parent_row.public_id=pub
    left join zap.members a on a.id=parent_row.member_id;
    return (select zap.reply(200,jsonb_build_object('posts',posts-50,'hasMore',jsonb_array_length(posts)>50,
        'rulesId',item.rules_id,'myVote',coalesce(max(choice) filter(where member_id=m.id),0),
        'likes',count(*) filter(where choice=1),'dislikes',count(*) filter(where choice=-1)))
        from zap.votes where public_id=pub and rules_id=item.rules_id);
end $$;

-- Narrow interface for desktop clients. No privileged credentials are distributed.
create or replace function public.zapretiks_api(verb text, route text, payload jsonb default '{}', session_id text default null)
returns jsonb language plpgsql security definer set search_path = '' as $$
declare
    caller zap.members;
    action text;
    client_id text;
begin
    if route is null or length(route)>164 or verb is null or verb not in ('GET','POST','PUT','DELETE') then
        return zap.reply(400);
    end if;
    if verb='GET' and route='api/catalog/feed' then return zap.feed(); end if;
    if verb='GET' and (route in ('api/solutions','api/catalog/metadata','api/catalog/snapshot') or route like 'api/people/%') then
        return zap.public_catalog(route);
    end if;
    if not (select accepting_writes from zap.settings) then
        return zap.fail(503,'Каталог обновляется. Попробуйте позже.');
    end if;
    if jsonb_typeof(payload) is distinct from 'object' or octet_length(payload::text)>524288 or length(session_id)>128 then
        return zap.reply(413);
    end if;
    if session_id is not null then
        select m.* into caller from zap.members m join zap.sessions t on t.member_id=m.id
        where t.fingerprint=zap.fingerprint(session_id) and t.expires_at>now();
    end if;
    if verb='POST' and route ~ '^api/account/(login|registration-code|reset-code|register|reset-password|logout)$' then
        action:=split_part(route,'/',3);
        delete from zap.limits where until_at<now();
        client_id:=split_part(coalesce(nullif(current_setting('request.headers',true),'')::jsonb->>'x-forwarded-for','unknown'),',',1);
        if not zap.take_slot('ip:'||left(client_id,80),40,interval '1 minute') or
           not zap.take_slot('auth',160,interval '1 minute') then return zap.reply(429); end if;
        return zap.account_api(action,payload,session_id,caller);
    end if;
    if verb='GET' and route ~ '^api/solutions/community-[a-f0-9]{32}/comments(/[0-9]+)?$' then
        return zap.discussion(caller,verb,route,payload);
    end if;
    if caller.id is null then return zap.reply(401); end if;
    -- Extend only an active session. Avoid a write for every request.
    update zap.sessions set expires_at=now()+interval '180 days'
        where fingerprint=zap.fingerprint(session_id) and member_id=caller.id
          and expires_at>now() and expires_at<now()+interval '179 days';
    if route='api/account/me' and verb='GET' then return zap.reply(200,zap.account_json(caller)); end if;
    if verb<>'GET' and not zap.take_slot('write:'||caller.id::text,60,interval '1 minute') then return zap.reply(429); end if;
    if route='api/account/me' and verb='PUT' then return zap.account_api('me',payload,session_id,caller); end if;
    if route ~ '^api/solutions/community-[a-f0-9]{32}/(comments(/[0-9]+)?|vote)$' then
        return zap.discussion(caller,verb,route,payload);
    end if;
    return zap.manage(caller,verb,route,payload);
exception
    when sqlstate 'ZP001' then return zap.fail(409,'В каталоге недостаточно места.');
    when data_exception or integrity_constraint_violation then return zap.fail(400,'Проверьте введённые данные.');
end $$;
revoke all on all functions in schema zap from public, anon, authenticated;
revoke all on function public.zapretiks_api(text,text,jsonb,text) from public, anon, authenticated;
grant execute on function public.zapretiks_api(text,text,jsonb,text) to anon;
notify pgrst,'reload schema';

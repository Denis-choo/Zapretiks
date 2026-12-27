-- The mail worker only sees a small batch requested by users. It cannot
-- read sessions, set passwords, choose the code or modify publications.
create or replace function public.zapretiks_mail(worker_key text, results jsonb default null)
returns jsonb language plpgsql security definer set search_path = '' as $$
declare
    config zap.settings;
    item zap.challenges;
    ack jsonb;
    raw bytea;
    n int;
    pin text;
    jobs jsonb := '[]';
begin
    if length(worker_key) is distinct from 64 or not exists(
        select from zap.settings where mail_key_hash=extensions.digest(worker_key,'sha256')
    ) then raise insufficient_privilege using message='Worker not authorized'; end if;

    select * into config from zap.settings for update;
    if config.mail_key_hash is distinct from extensions.digest(worker_key,'sha256') then
        raise insufficient_privilege using message='Worker not authorized';
    end if;
    -- PostgREST can pass a JSON null for the first poll, not SQL NULL.
    if results is not null and results <> 'null'::jsonb then
        if jsonb_typeof(results)<>'array' then raise data_exception using message='Expected receipts'; end if;
        for ack in select value from jsonb_array_elements(results) limit 8 loop
            if (ack->>'sent')::boolean then
                update zap.challenges set delivered=true where ticket=(ack->>'ticket')::uuid and claimed_at is not null;
            else
                delete from zap.challenges where ticket=(ack->>'ticket')::uuid and not delivered;
            end if;
        end loop;
        return '[]';
    end if;

    update zap.settings set last_poll=now() where singleton;
    if not config.accepting_writes then return '[]'; end if;
    if config.mail_day<>current_date then
        config.mail_count:=0;
        update zap.settings set mail_day=current_date, mail_count=0 where singleton;
    end if;
    for item in select * from zap.challenges where expires_at>now() and claimed_at is null
        order by requested limit least(8,greatest(0,90-config.mail_count)) for update skip locked
    loop
        loop
            raw:=extensions.gen_random_bytes(3);
            n:=get_byte(raw,0)*65536+get_byte(raw,1)*256+get_byte(raw,2);
            exit when n<16000000;
        end loop;
        pin:=lpad((n%1000000)::text,6,'0');
        update zap.challenges set code_hash=zap.fingerprint(item.ticket::text||':'||pin),
            claimed_at=now(),expires_at=now()+interval '10 minutes' where ticket=item.ticket;
        jobs:=jobs||jsonb_build_object('ticket',item.ticket,'email',item.email,
            'purpose',item.purpose,'code',pin);
    end loop;
    if jobs <> '[]'::jsonb then
        update zap.settings set mail_count=mail_count+jsonb_array_length(jobs) where singleton;
    end if;
    return jobs;
end $$;
revoke all on function public.zapretiks_mail(text,jsonb) from public, anon, authenticated;
grant execute on function public.zapretiks_mail(text,jsonb) to anon;

create or replace function zap.account_json(m zap.members)
returns jsonb language sql immutable set search_path = '' as $$
    select jsonb_build_object('id',m.id,'email',m.email,'nickname',m.nickname,
        'avatar',m.avatar,'isAdministrator',m.is_owner)
$$;

create or replace function zap.sign_in(m zap.members)
returns jsonb language plpgsql set search_path = '' as $$
declare ticket text:=encode(extensions.gen_random_bytes(32),'hex');
begin
    delete from zap.sessions where expires_at<=now();
    delete from zap.sessions where fingerprint in (
        select fingerprint from zap.sessions where member_id=m.id order by expires_at desc offset 7
    );
    insert into zap.sessions(fingerprint,member_id,expires_at)
        values (zap.fingerprint(ticket),m.id,now()+interval '180 days');
    return zap.reply(200,jsonb_build_object('token',ticket,'account',zap.account_json(m)));
end $$;

create or replace function zap.request_code(addr text, purpose_name text)
returns jsonb language plpgsql set search_path = '' as $$
declare config zap.settings; prior timestamptz;
begin
    if purpose_name='register' and exists (select from zap.members where email=addr and password_hash is not null) then
        return zap.fail(409,'Этот адрес уже зарегистрирован.');
    end if;
    select * into config from zap.settings for update;
    if config.mail_key_hash is null or config.last_poll is null or config.last_poll<now()-interval '5 minutes' then
        return zap.fail(503,'Отправка писем временно недоступна. Попробуйте позже.');
    end if;
    if purpose_name='reset' and not exists (select from zap.members where email=addr) then
        return zap.reply(202);
    end if;
    delete from zap.challenges where expires_at<=now();
    select requested into prior from zap.challenges where email=addr;
    if prior>now()-interval '60 seconds' then
        return zap.fail(429,'Код уже запрошен.')||jsonb_build_object('retry',ceil(extract(epoch from prior-now()))+60);
    end if;
    if (case when config.mail_day=current_date then config.mail_count else 0 end)
        + (select count(*) from zap.challenges where claimed_at is null)>=90 or
        not zap.take_slot('mail:'||addr,5,interval '1 hour') then
        return zap.fail(429,'Лимит писем исчерпан. Попробуйте позже.');
    end if;
    delete from zap.challenges where email=addr;
    insert into zap.challenges(email,purpose) values(addr,purpose_name);
    return zap.reply(202);
end $$;

create or replace function zap.account_api(action text, body jsonb, session_id text, caller zap.members)
returns jsonb language plpgsql set search_path = '' as $$
declare
    addr text:=lower(btrim(coalesce(body->>'email','')));
    nick text:=btrim(coalesce(body->>'nickname',''));
    pass text:=coalesce(body->>'password','');
    pin text:=coalesce(body->>'code','');
    ph text;
    m zap.members;
    challenge zap.challenges;
    reset boolean:=action='reset-password';
begin
    if action='logout' then
        delete from zap.sessions where fingerprint=zap.fingerprint(session_id);
        return zap.reply(204);
    end if;
    if action in ('register','me') then
        if length(nick) not between 2 and 32 or nick ~ '[^[:alnum:]А-Яа-яЁё ._-]' then
            return zap.fail(400,'Ник должен содержать от 2 до 32 букв, цифр, пробелов или знаков -_.');
        end if;
    end if;
    if action='me' then
        if caller.id is null then return zap.reply(401); end if;
        if not zap.image_ok(body->>'avatar') then return zap.fail(400,'Проверьте размер и формат аватарки.'); end if;
        update zap.members set nickname=nick, avatar=body->>'avatar' where id=caller.id returning * into m;
        return zap.reply(200,zap.account_json(m));
    end if;
    -- Strict single mailbox. In particular MailApp must never receive a list of recipients.
    if length(addr) not between 5 and 254 or addr !~ '^[a-z0-9._%+-]+@[a-z0-9-]+(\.[a-z0-9-]+)+$' then
        return zap.fail(400,'Проверьте адрес электронной почты.');
    end if;
    if action in ('registration-code','reset-code') then
        return zap.request_code(addr,case when action='registration-code' then 'register' else 'reset' end);
    end if;
    if length(pass) not between 8 and 128 then
        return zap.fail(400,'Пароль должен содержать от 8 до 128 символов.');
    end if;
    -- A fixed-length, peppered input keeps every character significant past bcrypt's 72-byte limit.
    ph:=encode(zap.fingerprint('password:'||pass),'base64');
    if action='login' then
        if not zap.take_slot('login:'||addr,12,interval '1 minute') then return zap.reply(429); end if;
        select * into m from zap.members where email=addr for update;
        if m.id is not null and m.password_hash is null then
            return zap.fail(400,'Для первого входа после переноса выберите «Забыли пароль?» и задайте новый пароль.');
        end if;
        if m.id is null or extensions.crypt(ph,m.password_hash) is distinct from m.password_hash then
            return zap.reply(401);
        end if;
        return zap.sign_in(m);
    end if;
    if not reset and action<>'register' then return zap.reply(404); end if;
    if not reset and exists (select from zap.members where email=addr and password_hash is not null) then
        return zap.fail(409,'Этот адрес уже зарегистрирован.');
    end if;

    select * into challenge from zap.challenges where email=addr and expires_at>now()
        and purpose=case when reset then 'reset' else 'register' end and code_hash is not null for update;
    if not found or challenge.attempts>=5 then
        return zap.fail(400,'Запросите новый код и проверьте почту.');
    end if;
    if pin !~ '^[0-9]{6}$' or zap.fingerprint(challenge.ticket::text||':'||pin) is distinct from challenge.code_hash then
        update zap.challenges set attempts=attempts+1 where ticket=challenge.ticket;
        return zap.fail(400,'Неверный код подтверждения.');
    end if;
    ph:=extensions.crypt(ph,extensions.gen_salt('bf',11));
    delete from zap.challenges where ticket=challenge.ticket;
    if reset then
        update zap.members set password_hash=ph where email=addr returning * into m;
        if not found then return zap.reply(400); end if;
        delete from zap.sessions where member_id=m.id;
        return zap.reply(204);
    end if;
    -- A reserved owner record can be activated only after verification of that exact mailbox.
    insert into zap.members(email,nickname,password_hash) values(addr,nick,ph)
        on conflict(email) do update set password_hash=excluded.password_hash,nickname=excluded.nickname
        where zap.members.password_hash is null returning * into m;
    if not found then return zap.fail(409,'Этот адрес уже зарегистрирован.'); end if;
    return zap.sign_in(m);
exception when unique_violation then
    return zap.fail(400,'Ник или почта уже заняты.');
end $$;

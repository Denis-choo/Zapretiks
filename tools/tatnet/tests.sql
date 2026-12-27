-- Runs against a fresh installation. PL/pgSQL subtransaction rolls back all sample users and messages.
do $test$
declare
    wk text:=encode(extensions.gen_random_bytes(32),'hex');
    pwd text:=encode(extensions.gen_random_bytes(28),'hex');
    r jsonb;
    owner_payload jsonb:=jsonb_build_object('email','owner@example.test','nickname','Владелец','password',pwd);
    author_payload jsonb:=jsonb_build_object('email','author@example.test','nickname','Тест Автор','password',pwd,'isAdministrator',true);
    author_token text;
    owner_token text;
    s jsonb;
    rid text;
    rule_key text;
    postid bigint;
    pubid text;
    n int;
    t text;
begin
    if exists(select from zap.members where email in ('author@example.test','owner@example.test')) or
        exists(select from zap.challenges) then raise exception 'Test requires an idle installation'; end if;
    if has_schema_privilege('anon','zap','USAGE') or has_table_privilege('anon','zap.members','select') or
        has_function_privilege('anon','zap.sign_in(zap.members)','execute') or
        not has_function_privilege('anon','public.zapretiks_api(text,text,jsonb,text)','execute') then
        raise exception 'role permissions'; end if;
    begin
        if not zap.image_ok('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9vkAAAAASUVORK5CYII=') or
            zap.image_ok('/9j/AAAAAAAAAAAA') or exists (select from zap.solutions where not zap.valid_solution(draft))
            then raise exception 'invalid cover or solution'; end if;
        update zap.settings set accepting_writes=true,mail_key_hash=extensions.digest(wk,'sha256'),mail_count=0;
        update zap.members set is_owner=false where is_owner;
        insert into zap.members(email,nickname,is_owner) values('owner@example.test','Тест Владелец',true);
        begin
            perform public.zapretiks_mail(repeat('0',64));
            raise exception 'worker was not protected';
        exception when insufficient_privilege then null;
        end;
        perform public.zapretiks_mail(wk,'null'::jsonb);
        r:=public.zapretiks_api('POST','api/account/registration-code',owner_payload);
        if r->>'status'<>'202' then raise exception 'owner mail %',r; end if;
        r:=public.zapretiks_mail(wk)->0;
        if r->>'purpose'<>'register' or r->>'code' !~ '^[0-9]{6}$' then raise exception 'missing code'; end if;
        perform public.zapretiks_mail(wk,jsonb_build_array(jsonb_build_object('ticket',r->>'ticket','sent',true)));
        r:=public.zapretiks_api('POST','api/account/register',owner_payload||jsonb_build_object('code',r->>'code'));
        owner_token:=r#>>'{body,token}';
        if owner_token is null or r#>>'{body,account,isAdministrator}'<>'true' then raise exception 'owner signup %',r->>'status'; end if;
        r:=public.zapretiks_api('POST','api/account/registration-code',owner_payload);
        if r->>'status'<>'409' then raise exception 'duplicate account'; end if;
        perform public.zapretiks_api('POST','api/account/registration-code',author_payload);
        r:=public.zapretiks_api('POST','api/account/registration-code',author_payload);
        if r->>'status'<>'429' then raise exception 'duplicate mail'; end if;
        t:=public.zapretiks_mail(wk)#>>'{0,code}';
        if public.zapretiks_mail(wk)<>'[]'::jsonb then raise exception 'duplicate delivery'; end if;
        r:=public.zapretiks_api('POST','api/account/reset-password',author_payload||jsonb_build_object('code',t));
        if r->>'status'<>'400' then raise exception 'code purpose'; end if;
        r:=public.zapretiks_api('POST','api/account/register',author_payload||jsonb_build_object('code',t));
        author_token:=r#>>'{body,token}';
        if author_token is null or r#>>'{body,account,isAdministrator}'<>'false' then raise exception 'author signup %',r->>'status'; end if;
        update zap.sessions set expires_at=now()-interval '1 minute' where fingerprint=zap.fingerprint(author_token);
        r:=public.zapretiks_api('GET','api/account/me','{}',author_token);
        if r->>'status'<>'401' then raise exception 'expired session accepted'; end if;
        update zap.sessions set expires_at=now()+interval '1 day' where fingerprint=zap.fingerprint(author_token);
        r:=public.zapretiks_api('GET','api/account/me','{}',author_token);
        if r->>'status'<>'200' or r#>>'{body,email}' is distinct from 'author@example.test' or
          not exists(select from zap.sessions where fingerprint=zap.fingerprint(author_token)
                     and expires_at>=now()+interval '179 days') then raise exception 'session renewal'; end if;
        r:=public.zapretiks_api('PUT','api/account/me','{"nickname":"Новый автор"}',author_token);
        if r#>>'{body,nickname}'<>'Новый автор' then raise exception 'rename'; end if;
        r:=public.zapretiks_api('GET','api/moderation/queue','{}',author_token);
        if r->>'status'<>'403' then raise exception 'moderator only'; end if;
        r:=public.zapretiks_api('GET','api/account/solutions');
        if r->>'status'<>'401' then raise exception 'author only'; end if;
        s:='{"id":"my-demo","name":"Пример","version":"1","description":"Демо","author":"подмена","category":"games",
            "includeDomains":["demo.example.test"],"excludeNetworks":["192.0.2.0/24"],"compatibleStrategies":["general.bat"]}';
        r:=public.zapretiks_api('POST','api/submissions',s||'{"includeDomains":["bad value"]}',author_token);
        if r->>'status'<>'400' then raise exception 'invalid domain'; end if;
        r:=public.zapretiks_api('POST','api/submissions',s,author_token);
        rid:=r#>>'{body,id}';
        if rid is null or r#>>'{body,status}' is distinct from 'approved' then raise exception 'submit %',r; end if;
        select public_id into pubid from zap.solutions where revision=rid::uuid;
        select value into r from jsonb_array_elements(public.zapretiks_api('GET','api/solutions')->'body') where value->>'id'=pubid;
        if pubid is null or r->>'author' is distinct from 'Новый автор' then raise exception 'not public or spoofed author'; end if;
        r:=public.zapretiks_api('POST','api/submissions',s,author_token);
        if r->>'status' is distinct from '200' or r#>>'{body,id}' is distinct from rid then raise exception 'retry'; end if;
    select value->>'rulesId' into rule_key from jsonb_array_elements(public.zapretiks_api('GET','api/catalog/feed')#>'{body,metadata}') where value->>'id'=pubid;
    if rule_key is null then raise exception 'missing public revision'; end if;
    t:='api/solutions/'||pubid;
    r:=public.zapretiks_api('PUT',t||'/vote',jsonb_build_object('choice',1,'rulesId',rule_key),author_token);
    if r->>'status'<>'400' then raise exception 'own vote'; end if;
    r:=public.zapretiks_api('PUT',t||'/vote',jsonb_build_object('choice',1,'rulesId',rule_key),owner_token);
    if r#>>'{body,likes}' is distinct from '1' then raise exception 'upvote %',r; end if;
    r:=public.zapretiks_api('PUT',t||'/vote',jsonb_build_object('choice',-1,'rulesId',rule_key),owner_token);
    if r#>>'{body,dislikes}' is distinct from '1' or r#>>'{body,likes}'<>'0' then raise exception 'vote change'; end if;
    r:=public.zapretiks_api('PUT',t||'/vote',jsonb_build_object('choice',0,'rulesId',rule_key),owner_token);
    if r#>>'{body,dislikes}' is distinct from '0' then raise exception 'clear vote'; end if;
    r:=public.zapretiks_api('POST',t||'/comments','{"message":"Проверка"}');
    if r->>'status'<>'401' then raise exception 'anonymous comment'; end if;
    r:=public.zapretiks_api('POST',t||'/comments','{"message":"Проверка"}',owner_token);
    postid:=(r#>>'{body,posts,0,id}')::bigint;
    r:=public.zapretiks_api('POST',t||'/comments',jsonb_build_object('message','Ответ','parentId',postid),author_token);
    if r#>>'{body,posts,0,quote}' is distinct from 'Проверка' or r#>>'{body,posts,0,isAuthor}'<>'true' then raise exception 'reply'; end if;
    if public.zapretiks_api('DELETE',t||'/comments/'||postid,'{}',author_token)->>'status'<>'403' then raise exception 'not moderator'; end if;
    perform public.zapretiks_api('DELETE',t||'/comments/'||postid,'{}',owner_token);
    r:=public.zapretiks_api('GET',t||'/comments');
    if jsonb_array_length(r#>'{body,posts}') is distinct from 1 or r#>>'{body,posts,0,quote}' is not null then raise exception 'removed parent'; end if;

        r:=public.zapretiks_api('PUT','api/solutions/'||pubid||'/rating','{"value":5}',author_token);
        if r->>'status'<>'400' then raise exception 'self vote'; end if;
        perform public.zapretiks_api('PUT','api/solutions/'||pubid||'/rating','{"value":5}',owner_token);
        perform public.zapretiks_api('PUT','api/solutions/'||pubid||'/rating','{"value":4}',owner_token);
        select value into r from jsonb_array_elements(public.zapretiks_api('GET','api/catalog/metadata')->'body') where value->>'id'=pubid;
        if r is null or (r->>'rating')::numeric is distinct from 4 or r->>'ratingCount'<>'1' then raise exception 'votes'; end if;
        r:=public.zapretiks_api('POST','api/submissions',s||'{"version":"2"}',author_token);
        if r#>>'{body,status}' is distinct from 'approved' then raise exception 'update not immediate'; end if;
        select value into r from jsonb_array_elements(public.zapretiks_api('GET','api/solutions')->'body') where value->>'id'=pubid;
        if r->>'version' is distinct from '2' then raise exception 'lost published version'; end if;
        r:=public.zapretiks_api('POST','api/submissions',s||'{"id":"second-test"}',author_token);
        if r->>'status' is distinct from '201' then raise exception 'third publication'; end if;
        r:=public.zapretiks_api('POST','api/submissions',s||'{"id":"fourth-test"}',author_token);
        if r->>'status' is distinct from '429' then raise exception 'publication limit'; end if;
        for n in 2..6 loop
            r:=public.zapretiks_api('POST','api/solutions/'||pubid||'/comments',jsonb_build_object('message','Тест '||n),author_token);
            if (n=6 and r->>'status' is distinct from '429') or (n<6 and r->>'status' is distinct from '200') then
                raise exception 'comment limit % %',n,r->>'status';
            end if;
        end loop;
        r:=public.zapretiks_api('DELETE','api/moderation/solutions/'||pubid,'{}',owner_token);
        if r->>'status'<>'204' then raise exception 'removal'; end if;
        r:=public.zapretiks_api('POST','api/account/reset-code',author_payload);
        t:=public.zapretiks_mail(wk)#>>'{0,code}';
        r:=public.zapretiks_api('POST','api/account/reset-password',author_payload||jsonb_build_object('code',t,'password',pwd||'2'));
        if r->>'status'<>'204' then raise exception 'reset'; end if;
        r:=public.zapretiks_api('GET','api/account/solutions','{}',author_token);
        if r->>'status'<>'401' then raise exception 'session survived reset'; end if;
        r:=public.zapretiks_api('POST','api/account/login',author_payload);
        if r->>'status'<>'401' then raise exception 'old password'; end if;
        r:=public.zapretiks_api('POST','api/account/login',author_payload||jsonb_build_object('password',pwd||'2'));
        if r->>'status'<>'200' then raise exception 'new password'; end if;
        perform public.zapretiks_api('POST','api/account/logout','{}',owner_token);
        r:=public.zapretiks_api('GET','api/moderation/queue','{}',owner_token);
        if r->>'status'<>'401' then raise exception 'logout'; end if;
        raise sqlstate 'ZP099';
    exception when sqlstate 'ZP099' then null;
    end;
end $test$;

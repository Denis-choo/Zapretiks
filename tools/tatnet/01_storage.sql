-- Deploy in order with 02, 03 and 04 in one transaction on TatNet Supabase.
-- The REST gateway exposes public, never the private tables below.
create schema if not exists zap;
revoke all on schema zap from public, anon, authenticated;
alter default privileges in schema zap revoke execute on functions from public;

create table if not exists zap.settings (
    singleton boolean primary key default true check (singleton),
    pepper bytea not null default extensions.gen_random_bytes(32),
    mail_key_hash bytea,
    last_poll timestamptz,
    mail_day date not null default current_date,
    mail_count int not null default 0,
    accepting_writes boolean not null default false
);
insert into zap.settings(singleton) values(true) on conflict do nothing;

create table if not exists zap.members (
    id uuid primary key default gen_random_uuid(),
    email text unique not null check (email=lower(trim(email))),
    nickname text not null,
    avatar text,
    password_hash text,
    is_owner boolean not null default false
);
create unique index if not exists one_owner on zap.members(is_owner) where is_owner;
create unique index if not exists unique_nickname on zap.members(lower(nickname));

create table if not exists zap.sessions (
    fingerprint bytea primary key,
    member_id uuid not null references zap.members,
    expires_at timestamptz not null default now()+interval '180 days'
);
create index if not exists member_sessions on zap.sessions(member_id);
create table if not exists zap.challenges (
    email text primary key,
    purpose text not null check (purpose in ('register','reset')),
    ticket uuid unique not null default gen_random_uuid(),
    requested timestamptz not null default now(),
    expires_at timestamptz not null default now()+interval '10 minutes',
    claimed_at timestamptz,
    delivered boolean not null default false,
    code_hash bytea,
    attempts int not null default 0
);
create table if not exists zap.limits (
    bucket text primary key, hits int not null, until_at timestamptz not null
);

create table if not exists zap.solutions (
    public_id text primary key check (public_id ~ '^community-[a-f0-9]{32}$'),
    member_id uuid references zap.members,
    local_id text not null,
    revision uuid unique not null default gen_random_uuid(),
    status text not null check (status in ('pending','rejected','approved')),
    draft jsonb not null check ((draft->>'id'=public_id) is true),
    published jsonb check (published is null or (published->>'id'=public_id) is true),
    reason text, published_at timestamptz, removed_at timestamptz,
    created_at timestamptz not null default clock_timestamp()
);
create unique index if not exists member_solutions on zap.solutions(member_id,lower(local_id));
create table if not exists zap.ratings (
    public_id text references zap.solutions,
    voter uuid references zap.members,
    value smallint not null check(value between 1 and 5),
    primary key(public_id,voter)
);

revoke all on all tables in schema zap from public, anon, authenticated;
alter table zap.settings enable row level security;
alter table zap.members enable row level security;
alter table zap.sessions enable row level security;
alter table zap.challenges enable row level security;
alter table zap.limits enable row level security;
alter table zap.solutions enable row level security;
alter table zap.ratings enable row level security;

create or replace function zap.reply(code int, payload jsonb default null) returns jsonb
language sql immutable set search_path = '' as $$
 select jsonb_build_object('status',code,'body',payload)
$$;
create or replace function zap.fail(code int, message text) returns jsonb
language sql immutable set search_path = '' as $$
 select zap.reply(code,jsonb_build_object('error',message))
$$;
create or replace function zap.take_slot(k text, capacity integer, span interval) returns boolean
language plpgsql set search_path = '' as $$
declare used int;
begin
    insert into zap.limits as l values(k,1,now()+span)
    on conflict(bucket) do update set
        hits=case when l.until_at<=now() then 1 else l.hits+1 end,
        until_at=case when l.until_at<=now() then now()+span else l.until_at end
    returning hits into used;
    return used<=capacity;
end $$;

create or replace function zap.fingerprint(s text) returns bytea
language sql stable strict set search_path = '' as $$
 select extensions.hmac(convert_to(s,'utf8'),pepper,'sha256') from zap.settings
$$;
create or replace function zap.image_ok(s text) returns boolean
language plpgsql immutable set search_path = '' as $$
declare
    data bytea;
    n int;
    pos int;
    kind bytea;
    seen boolean:=false;
    part int;
    tag int;
begin
    if s is null then return true; end if;
    if length(s) not between 16 and 131072 or s ~ '[^a-zA-Z0-9+/=]' then return false; end if;
    data:=decode(s,'base64');
    n:=length(data);
    if n>98304 then return false; end if;
    -- Match CoverImageData.TryReadSize. pos is zero-based, substr(bytea,...) is one-based.
    if substr(data,1,16)=decode('89504e470d0a1a0a0000000d49484452','hex') then
        if n<33 or substr(data,17,2)<>decode('0000','hex') or get_byte(data,18)*256+get_byte(data,19) not between 1 and 512
            or substr(data,21,2)<>decode('0000','hex') or get_byte(data,22)*256+get_byte(data,23) not between 1 and 512
        then return false; end if;
        pos:=33;
        while pos<=n-12 loop
            if get_byte(data,pos)<>0 then return false; end if;
            part:=get_byte(data,pos+1)*65536+get_byte(data,pos+2)*256+get_byte(data,pos+3);
            if part>n-pos-12 then return false; end if;
            kind:=substr(data,pos+5,4);
            pos:=pos+12+part;
            if kind='IDAT'::bytea then seen:=seen or part>0;
            elsif kind='IEND'::bytea then return seen and part=0 and pos=n;
            elsif kind in ('IHDR'::bytea,'acTL'::bytea) then return false; end if;
        end loop;
    elsif substr(data,1,2)=decode('ffd8','hex') and substr(data,n-1)=decode('ffd9','hex') then
        pos:=2;
        while pos<n-3 and get_byte(data,pos)=255 loop
            while pos<n and get_byte(data,pos)=255 loop pos:=pos+1; end loop;
            if pos>=n-2 then return false; end if;
            tag:=get_byte(data,pos);
            pos:=pos+1;
            part:=get_byte(data,pos)*256+get_byte(data,pos+1);
            if part<2 or part>n-pos then return false; end if;
            if tag=218 then return seen and part<n-pos-2; end if;
            if tag in (192,193,194) then
                if seen or part<8 or get_byte(data,pos+2)<>8
                    or get_byte(data,pos+3)*256+get_byte(data,pos+4) not between 1 and 512
                    or get_byte(data,pos+5)*256+get_byte(data,pos+6) not between 1 and 512
                then return false; end if;
                seen:=true;
            elsif tag between 192 and 207 and tag not in (196,204) then return false; end if;
            pos:=pos+part;
        end loop;
    end if;
    return false;
exception when data_exception then return false;
end $$;

\set ON_ERROR_STOP on
-- Выполняет владелец схем после EF. Два логина передаются через psql -v operations=... -v finance=...
begin;
revoke all on schema finance, finance_inbox from public, :"operations", :"finance";
revoke all on all tables in schema finance, finance_inbox from public, :"operations", :"finance";
grant usage on schema finance_inbox, finance to :"finance";
grant select, insert on finance_inbox."Snapshots", finance."Decisions" to :"finance";

-- Не допускаем совпадения ролей, унаследованных прав владельца и привилегий записи в рабочий учёт.
select set_config('avers.operations', :'operations', true), set_config('avers.finance', :'finance', true);
do $$
declare
    op text := current_setting('avers.operations');
    fin text := current_setting('avers.finance');
    t text;
begin
    if op = fin or pg_has_role(op, fin, 'MEMBER') or pg_has_role(fin, op, 'MEMBER')
        or has_schema_privilege(fin, 'finance', 'CREATE') or has_schema_privilege(fin, 'finance_inbox', 'CREATE')
        or has_table_privilege(fin, 'public."Payments"', 'INSERT,UPDATE,DELETE,TRUNCATE')
        or has_table_privilege(fin, 'public."Users"', 'INSERT,UPDATE,DELETE,TRUNCATE') then
        raise exception 'Separate non-owner service logins required';
    end if;
    foreach t in array array['finance."Decisions"', 'finance_inbox."Snapshots"'] loop
        if has_table_privilege(op, t, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE')
            or has_table_privilege(fin, t, 'UPDATE,DELETE,TRUNCATE,TRIGGER')
            or pg_has_role(op, (select relowner from pg_class where oid = t::regclass), 'MEMBER')
            or pg_has_role(fin, (select relowner from pg_class where oid = t::regclass), 'MEMBER') then
            raise exception 'Unsafe finance privileges on %', t;
        end if;
    end loop;
end $$;
commit;

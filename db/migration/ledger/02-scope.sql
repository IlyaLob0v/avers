-- На одноразовой восстановленной копии после transfer.sql и 01-schema.sql.
-- На каждого абонента из старой свёртки допустимо ровно одно подтверждённое назначение.
create table ledger.scope (
    subscriber_id integer primary key references public."Subscribers"("Id"),
    account_id text not null unique check (btrim(account_id) <> ''),
    organization text not null check (btrim(organization) <> ''),
    agreement text not null check (btrim(agreement) <> ''),
    service text not null check (btrim(service) <> ''),
    basis text not null check (btrim(basis) <> ''),
    cutover date,
    debt numeric(18,2), advance numeric(18,2),
    check ((cutover is null and debt is null and advance is null)
        or (cutover is not null and extract(day from cutover) = 1
            and debt is not null and debt >= 0 and advance is not null and advance >= 0))
);

-- Только дата фактического поступления определяет включение оплаты после среза.
-- Месяц услуги сохраняется даже у оплаты старой задолженности после среза.
create view ledger.archive_check as
select j.subscriber_id, date_trunc('month', j.period)::date as period,
       sum(j.amount) as total, count(*) as operations,
       bool_or(j.amount < 0 or round(j.amount, 2) <> j.amount or j.paid_at is null) as invalid,
       bool_or(s.cutover is null or j.paid_at::date >= s.cutover) as in_scope
  from jack_archive.payment_history j join ledger.scope s using (subscriber_id)
 where j.period >= date '1998-01-01'
 group by 1, 2;

create view ledger.exceptions as
with monthly as (
    select s.subscriber_id, s.cutover, p."Id" as id, p."Amount" as amount, p."Tariff" as tariff,
           p."PaidAt" as paid_at, p."ImportedFromJack" as archived,
           case when p."Month" between 1 and 12 and p."Year" between 1998 and 9999
                then make_date(p."Year", p."Month", 1) end as period
      from ledger.scope s join public."Payments" p on p."SubscriberId" = s.subscriber_id
)
select subscriber_id, period, id, issue from (
    select subscriber_id, period, id, case
        when m.id is null then 'Архив без месячной строки'
        when period is null then 'Неверный месяц'
        when m.tariff < 0 or m.amount < 0 or a.invalid then 'Проверить знак, точность или дату'
        when m.archived and (a.operations is null or a.total is distinct from m.amount) then 'Архив не совпадает с месячной суммой'
        when not m.archived and a.operations is not null then 'Возможная отмена или замена архивного платежа'
        when m.amount is not null and not m.archived and m.paid_at is null then 'Неизвестна дата оплаты'
    end as issue
    from monthly m full join ledger.archive_check a using (subscriber_id, period)
    where m.cutover is null or period is null or period >= m.cutover or m.paid_at >= m.cutover or a.in_scope
) q where issue is not null;

-- Сопоставление набора нельзя менять после начала загрузки.
create function ledger.reject_change() returns trigger language plpgsql as $$
begin
    raise exception 'Изменение истории теневого журнала запрещено';
end $$;
create trigger immutable_events before update or delete or truncate on ledger."Events"
    for each statement execute function ledger.reject_change();

-- Выполнять на остановленной копии. При любой ошибке весь набор откатывается.
begin isolation level repeatable read;
lock table ledger.scope, ledger.historical_approval, jack_archive.payment_history, public."Payments" in share mode;
do $$
begin
    if not exists (select from ledger.scope) then raise exception 'Нет согласованного участка'; end if;
    if exists (select from ledger.exceptions) then raise exception 'Проверьте ledger.exceptions'; end if;
end $$;

-- Повторная загрузка того же лицевого счёта отклоняется уникальными ключами.
insert into ledger."Accounts" ("Id","Organization","SubscriberId","Agreement","Service","Currency","Revision")
select account_id, organization, subscriber_id, agreement, service, 'RUB', 1 from ledger.scope;

insert into ledger."Events" ("AccountId","Key","Kind","Date","Amount","Actor","Basis")
select account_id, 'opening:' || subscriber_id || ':' || kind, kind, cutover, amount, current_user, basis
  from ledger.scope cross join lateral (values ('OpeningDebt',debt),('OpeningAdvance',advance)) v(kind,amount)
 where cutover is not null and amount > 0;

-- Tariff здесь уже сумма месяца, а не цена одного отвода.
insert into ledger."Events" ("AccountId","Key","Kind","Date","Amount","Actor","Basis","Period")
select s.account_id, 'avers:charge:' || p."Id", 'Charge', m.period, p."Tariff", current_user, s.basis, m.period
  from ledger.scope s join public."Payments" p on p."SubscriberId" = s.subscriber_id
 cross join lateral (select make_date(p."Year",p."Month",1) as period) m
 where s.cutover is null or m.period >= s.cutover;

insert into ledger."Events" ("AccountId","Key","Kind","Date","Amount","Actor","Basis","Period","Channel")
select s.account_id, 'jack:pay:' || j.payid, 'Payment', j.paid_at::date, j.amount,
       coalesce(nullif(btrim(j.recorded_by),''),current_user), s.basis, date_trunc('month',j.period)::date, j.source
  from jack_archive.payment_history j join ledger.scope s using (subscriber_id)
 where j.period >= date '1998-01-01' and (s.cutover is null or j.paid_at::date >= s.cutover)
union all
select s.account_id, 'avers:pay:' || p."Id", 'Payment', p."PaidAt", p."Amount",
       coalesce(nullif(btrim(p."RecordedBy"),''),current_user), s.basis, make_date(p."Year",p."Month",1), p."Source"
  from public."Payments" p join ledger.scope s on p."SubscriberId" = s.subscriber_id
 where not p."ImportedFromJack" and p."Amount" is not null and (s.cutover is null or p."PaidAt" >= s.cutover);

-- Назначение переносится только при полном совпадении суммы месяца с явно указанными платежами.
-- Частичные, с переплатой и вне периода остаются для ручного решения.
with matched as (
    select "AccountId", "Period", sum("Amount") as amount from ledger."Events"
     where "Kind" = 'Payment' group by 1, 2
)
insert into ledger."Events" ("AccountId","Key","Kind","Date","Amount","Actor","Basis","Payment","Charge")
select p."AccountId", 'apply:' || p."Key", 'Allocate', greatest(p."Date",c."Date"), p."Amount",
       current_user, s.basis, p."Key", c."Key"
  from ledger.scope s join ledger."Events" p on s.account_id = p."AccountId"
  join matched m on m."AccountId" = p."AccountId" and m."Period" = p."Period"
  join ledger."Events" c on c."AccountId" = p."AccountId" and c."Period" = p."Period"
 where c."Kind" = 'Charge' and p."Kind" = 'Payment' and p."Amount" > 0 and m.amount = c."Amount";

-- Независимый контроль количества и сумм по источнику, включая нулевые платежи.
create table ledger.control as
with expected as (
    select s.account_id, 'Charge' as kind, '' as channel, p."Tariff" as amount
      from ledger.scope s join public."Payments" p on p."SubscriberId" = s.subscriber_id
     where s.cutover is null or make_date(p."Year",p."Month",1) >= s.cutover
    union all
    select s.account_id, 'Payment', coalesce(p."Source",''), p."Amount"
      from ledger.scope s join public."Payments" p on p."SubscriberId" = s.subscriber_id
     where not p."ImportedFromJack" and p."Amount" is not null and (s.cutover is null or p."PaidAt" >= s.cutover)
    union all
    select s.account_id, 'Payment', coalesce(j.source,''), j.amount
      from ledger.scope s join jack_archive.payment_history j using(subscriber_id)
     where j.period >= date '1998-01-01' and (s.cutover is null or j.paid_at::date >= s.cutover)
    union all
    select account_id, kind, '', amount from ledger.scope
     cross join lateral (values ('OpeningDebt',debt),('OpeningAdvance',advance)) v(kind,amount)
     where amount > 0
), src as (
    select account_id, kind, channel, count(*) as n, sum(amount) as total from expected group by 1,2,3
), dst as (
    select "AccountId" as account_id, "Kind" as kind, coalesce("Channel",'') as channel, count(*) as n, sum("Amount") as total
      from ledger."Events" join ledger.scope on account_id = "AccountId"
     where "Kind" in ('Charge','Payment','OpeningDebt','OpeningAdvance') group by 1,2,3
)
select account_id, kind, channel, src.n as source_count, dst.n as target_count,
       src.total as source_sum, dst.total as target_sum
  from src full join dst using(account_id,kind,channel);
do $$
begin
    if exists (select from ledger.control where source_count is distinct from target_count
                                           or source_sum is distinct from target_sum)
    then raise exception 'Количество или сумма операций не совпадают'; end if;
end $$;

create trigger immutable_scope before insert or update or delete or truncate on ledger.scope
    for each statement execute function ledger.reject_change();
create trigger immutable_approval before insert or update or delete or truncate on ledger.historical_approval
    for each statement execute function ledger.reject_change();
commit;

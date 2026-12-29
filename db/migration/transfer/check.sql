-- Сверка после переноса: legacy (копия JACK) против таблиц Аверса. Повторяемый скрипт, данные не меняет,
-- кроме таблицы итогов recon.transfer_check. Если хоть одна проверка не сошлась — завершается ошибкой.
--
-- Проверки «РАСХОЖДЕНИЕ» останавливают переезд. Строки «справка» — то, что не переносится по правилам
-- (пустые абоненты, проверки подключения, ранние оплаты только в архиве): их надо прочитать глазами, но они не ошибка.
-- Сверка с цифрами бухгалтерии и 50 карточек вручную — отдельно, см. docs/12-cutover-plan.md.

create schema if not exists recon;
drop table if exists recon.transfer_check;
create table recon.transfer_check (
    n       serial primary key,
    title   text not null,
    jack    numeric,
    avers   numeric,
    status  text not null
);

drop table if exists pg_temp.subscriber_ids;
create temp table subscriber_ids as select "Id" as id from "Subscribers";

-- Число абонентов и баланс не выявляют перепутанные квартиры или подмену карточки без оплат.
-- В закрытом списке расхождений только ключи, в отчёте только количество.
create or replace view recon.card_mismatches as
with expected as (
    select p.* from legacy.physpers p
     where not exists (select from legacy.avers_empty_client e where e.physicalpersonid = p.physicalpersonid)
)
select coalesce(p.physicalpersonid, s."Id") as subscriber_id
  from expected p full join public."Subscribers" s on s."Id" = p.physicalpersonid
 where p.physicalpersonid is null or s."Id" is null
    or (s."Account", s."HouseId", s."Apartment", s."Section", s."InnerCode",
        s."LastName", s."FirstName", s."Patronymic", s."Phone")
       is distinct from
       (p.physicalpersonid::text, p.buildingid, p.flatno::text, coalesce(nullif(p.section, 0)::text, ''),
        coalesce(trim(p.inventno), ''), coalesce(trim(p.surname), ''), coalesce(trim(p.name), ''),
        coalesce(trim(p.patronymicname), ''), coalesce(trim(p.phone), ''));

-- Псевдослучайный порядок ключей даёт одну и ту же выборку на неизменной копии.
-- Берём ключи из источника, чтобы пропавшая при переносе карточка не выпала из отбора.
create or replace view recon.ads_sample as
select p.physicalpersonid as subscriber_id
  from legacy.physpers p
 where not exists (select from legacy.avers_empty_client e where e.physicalpersonid = p.physicalpersonid)
 order by md5('avers-ads:' || p.physicalpersonid::text) collate "C", p.physicalpersonid
 limit 50;

insert into recon.transfer_check (title, jack, avers, status)
select title, jack, avers, case when jack = avers then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from (values
    ('Расхождения в карточках абонентов', 0, (select count(*) from recon.card_mismatches)),
    ('Улицы', (select count(*) from legacy.streets), (select count(*) from "Streets")),
    ('Дома', (select count(*) from legacy.building), (select count(*) from "Houses")),
    ('Абоненты (без пустых)',
        (select count(*) from legacy.physpers) - (select count(*) from legacy.avers_empty_client),
        (select count(*) from "Subscribers")),
    ('Заявки (без проверок подключения)',
        (select count(*) from legacy.demands where (checkconnect = 1 and demandcode in (0, 524288)) is not true),
        (select count(*) from "Tickets")),
    ('ППР', (select count(*) from legacy.ppr_table), (select count(*) from "PprEntries")),
    ('Квитанции ПЖРЭУ с 1998 года, штук',
        (select count(*) from legacy.post_pay_attr a join subscriber_ids s on s.id = a.physicalpersonid
          where a.paydate >= date '1998-01-01'),
        (select count(*) from "UnifiedReceipts")),
    ('Оплаты с 1998 года, сумма',
        (select coalesce(sum(p.summpay), 0) from legacy.abn_pay p join subscriber_ids s on s.id = p.physicalpersonid
          where p.payfordate >= date '1998-01-01'),
        (select coalesce(sum("Amount"), 0) from "Payments")),
    ('Начисления, сумма',
        (select coalesce(sum(t), 0) from (select round(sum(a.amount), 2) as t from legacy.avers_accrual a
                                            join subscriber_ids s on s.id = a.physicalpersonid
                                           group by a.physicalpersonid, date_trunc('month', a.month)) x),
        (select coalesce(sum("Tariff"), 0) from "Payments"))
  ) v(title, jack, avers);

-- Сравниваем исходные операции по PAYID, включая даты, источник и сумму.
with jack as (
    select p.payid, p.physicalpersonid, p.payfordate, p.paydate, p.summpay, p.paytypeid, p.conntypeid, p.dateoflastupdate,
           case when exists (select from legacy.post_pay_attr a where a.payid = p.payid)
                then 'ПЖРЭУ' else trim(t.paytype) end, p.username
      from legacy.abn_pay p
      left join legacy.pay_type t on t.paytypeid = p.paytypeid
), archive as (
    select payid, subscriber_id, period, paid_at, amount, pay_type_id, connection_type_id, updated_at, source, recorded_by
      from jack_archive.payment_history
), differences as (
    (select * from jack except select * from archive)
    union all
    (select * from archive except select * from jack)
)
insert into recon.transfer_check (title, jack, avers, status)
select 'Расхождения в исходных операциях по PAYID', 0, count(*),
       case when count(*) = 0 then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from differences;

-- Сверяем оплату каждого абонента за каждый месяц, включая различие между нулём и отсутствием оплаты.
with jack as (
    select p.physicalpersonid as id, date_trunc('month', p.payfordate)::date as period, sum(p.summpay) as amount
      from legacy.abn_pay p join subscriber_ids s on s.id = p.physicalpersonid
     where p.payfordate >= date '1998-01-01'
     group by 1, 2
), avers as (
    select "SubscriberId" as id, make_date("Year", "Month", 1) as period, "Amount" as amount, "ImportedFromJack" as imported
      from "Payments"
     where "Amount" is not null
)
insert into recon.transfer_check (title, jack, avers, status)
select 'Лицевые счета и месяцы с расхождением по оплате', 0, count(*),
       case when count(*) = 0 then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from jack j full join avers a using (id, period)
 where j.amount is distinct from a.amount or a.imported is false;

-- Начисление каждого абонента за каждый месяц: общие итоги могут скрыть компенсирующие перестановки.
with jack as (
    select a.physicalpersonid as id, date_trunc('month', a.month)::date as period, round(sum(a.amount), 2) as tariff
      from legacy.avers_accrual a join subscriber_ids s on s.id = a.physicalpersonid
     group by 1, 2
), avers as (
    select "SubscriberId" as id, make_date("Year", "Month", 1) as period, "Tariff" as tariff from "Payments"
)
insert into recon.transfer_check (title, jack, avers, status)
select 'Лицевые счета и месяцы с расхождением по начислению', 0, count(*),
       case when count(*) = 0 then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from jack j full join avers a using (id, period)
 where coalesce(j.tariff, 0) <> coalesce(a.tariff, 0);

-- Помесячно: оплаты и начисления по каждому месяцу. Число месяцев, где не сошлось, должно быть 0.
with jack as (
    select date_trunc('month', month)::date as month, round(sum(amount), 2) as charged, 0::numeric as paid
      from legacy.avers_accrual a join subscriber_ids s on s.id = a.physicalpersonid
     group by a.physicalpersonid, 1
    union all
    select date_trunc('month', payfordate)::date, 0, summpay
      from legacy.abn_pay p join subscriber_ids s on s.id = p.physicalpersonid
     where payfordate >= date '1998-01-01'
), jack_month as (
    select month, sum(charged) as charged, sum(paid) as paid from jack group by month
), avers_month as (
    select make_date("Year", "Month", 1) as month, sum("Tariff") as charged, coalesce(sum("Amount"), 0) as paid
      from "Payments" group by 1
)
insert into recon.transfer_check (title, jack, avers, status)
select 'Месяцы, где не сошлись начисления или оплаты', 0, count(*), case when count(*) = 0 then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from jack_month j
  full join avers_month a on a.month = j.month
 where coalesce(j.charged, 0) <> coalesce(a.charged, 0) or coalesce(j.paid, 0) <> coalesce(a.paid, 0);

-- Долг (начислено − оплачено) по каждому абоненту за все перенесённые месяцы.
with jack as (
    select physicalpersonid as id, sum(t) as debt
      from (select a.physicalpersonid, round(sum(a.amount), 2) as t from legacy.avers_accrual a
             group by a.physicalpersonid, date_trunc('month', a.month)
            union all
            select physicalpersonid, -summpay from legacy.abn_pay where payfordate >= date '1998-01-01') x
     where physicalpersonid in (select id from subscriber_ids)
     group by 1
), avers as (
    select "SubscriberId" as id, sum("Tariff" - coalesce("Amount", 0)) as debt from "Payments" group by 1
)
insert into recon.transfer_check (title, jack, avers, status)
select title, jack, avers, case when jack = avers then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from (select 'Долг всех абонентов, сумма' as title,
               (select coalesce(sum(debt), 0) from jack) as jack, (select coalesce(sum(debt), 0) from avers) as avers
        union all
        select 'Абоненты, у которых не сошёлся долг', 0,
               (select count(*) from jack j full join avers a on a.id = j.id where coalesce(j.debt, 0) <> coalesce(a.debt, 0))) v;

-- Производные итоги должны совпадать с исходными рабочими месяцами.
with monthly as (
    select "SubscriberId" as id, "Year" as year, sum("Tariff") as charged,
           sum(coalesce("Amount", 0)) as paid, count(*) filter (where "Amount" is null) as unpaid
      from "Payments" group by 1, 2
), yearly as (
    select "SubscriberId" as id, "Year" as year, "Charged" as charged, "Paid" as paid, "Unpaid" as unpaid
      from "PaymentYearTotals"
)
insert into recon.transfer_check (title, jack, avers, status)
select 'Годовые итоги с расхождением по рабочим месяцам', 0, count(*),
       case when count(*) = 0 then 'совпадает' else 'РАСХОЖДЕНИЕ' end
  from monthly m full join yearly y using (id, year)
 where coalesce(m.charged, 0) <> coalesce(y.charged, 0) or coalesce(m.paid, 0) <> coalesce(y.paid, 0)
    or coalesce(m.unpaid, 0) <> coalesce(y.unpaid, 0);

-- Справка: что не переносится по правилам.
insert into recon.transfer_check (title, jack, avers, status) values
    ('Пустые абоненты для заявок на дом (не переносятся)', (select count(*) from legacy.avers_empty_client), null, 'справка'),
    ('Проверки подключения без заявки (не переносятся)',
        (select count(*) from legacy.demands where checkconnect = 1 and demandcode in (0, 524288)), null, 'справка'),
    ('Оплаты до 1998 года (сохранены в исходном архиве), штук',
        (select count(*) from legacy.abn_pay where payfordate < date '1998-01-01'), null, 'справка'),
    ('Платежи в 0 рублей (месяц считается оплаченным)',
        (select count(*) from legacy.abn_pay where summpay = 0 and payfordate >= date '1998-01-01'), null, 'справка'),
    ('Уволенные механики (не переносятся)',
        (select count(*) from legacy.workman where sackingdate is not null), null, 'справка'),
    ('Действующие льготы, которые ведёт МФЦ (у абонента «не применяется»)',
        (select count(distinct r.physicalpersonid) from legacy.privroll r join legacy.social s on s.socialpositionid = r.socialpositionid
          where r.enddate is null
            and translate(trim(s.socialpositionname), 'АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ',
                          'абвгдеёжзийклмнопрстуфхцчшщъыьэюя') not in ('юридическое лицо', 'коллективная оплата', 'коллективный усилитель в квартире')),
        null, 'справка');

select title as "Проверка", jack as "JACK", avers as "Аверс", status as "Итог" from recon.transfer_check order by n;

do $$
begin
    if exists (select from recon.transfer_check where status = 'РАСХОЖДЕНИЕ') then
        raise exception 'ИТОГ: есть расхождения, переезд не принимать';
    end if;
    raise notice 'ИТОГ: перенос сошёлся';
end $$;

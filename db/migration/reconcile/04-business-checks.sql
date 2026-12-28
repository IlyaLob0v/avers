-- Сверка с цифрами бухгалтерии. Повторяемый скрипт.
--
-- Эталоны — из бумажной сверки бухгалтерии (docs/04-db-migration-plan.md, раздел 5).
-- Запросы к реальной копии JACK требуют подтверждения бухгалтерией (db/migration/mapping.md).
-- Каждый запрос должен вернуть ровно одну строку с одним числом, например:
--   update recon.business_check set query = 'select sum(...) from legacy.... where ...' where code = 'oek_2026_08';

create table if not exists recon.business_check (
    code     text primary key,
    title    text not null,
    period   text not null,
    expected numeric(14, 2) not null,
    query    text,
    note     text
);
comment on table recon.business_check is 'Эталонные суммы бухгалтерии и запросы, которые должны их повторить';

insert into recon.business_check (code, title, period, expected, note) values
    ('oek_2026_08',      'Сверка ОЭК',      '2026-08', 4914739.57, 'Бумажная сверка бухгалтерии за август 2026'),
    ('physical_2026_08', 'Физлица',         '2026-08', 5447224.99, 'Бумажная сверка бухгалтерии за август 2026'),
    ('total_2026_08',    'Итого',           '2026-08', 5669697.49, 'Бумажная сверка бухгалтерии за август 2026')
on conflict (code) do nothing;

create or replace function recon.run_business_checks()
returns table (code text, title text, period text, expected numeric, actual numeric, difference numeric, status text)
language plpgsql stable as $$
declare
    b record;
    result_row record;
    amount json;
begin
    for b in select * from recon.business_check order by code loop
        code := b.code;
        title := b.title;
        period := b.period;
        expected := b.expected;
        actual := null;
        difference := null;
        if b.query is null or b.query ~ '^[[:space:]]*$' then
            status := 'запрос не задан';
        else
            begin
                -- STRICT проверяет строки, а json_each сохраняет даже одноимённые столбцы.
                execute b.query into strict result_row;
                select value into strict amount from json_each(row_to_json(result_row));
                if json_typeof(amount) <> 'number' then
                    raise exception 'Ожидалась числовая сумма без NULL';
                end if;
                actual := amount::text::numeric;
                difference := actual - b.expected;
                status := case when difference = 0 then 'совпадает' else 'РАСХОЖДЕНИЕ' end;
            exception when no_data_found or too_many_rows then
                status := 'ошибка запроса: ожидается одна строка и один столбец с суммой';
            when others then
                status := 'ошибка запроса: ' || sqlerrm;
            end;
        end if;
        return next;
    end loop;
end
$$;

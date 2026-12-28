#!/usr/bin/env bash
# Только для пустой БД в одноразовом контейнере PostgreSQL из CI.
set -euo pipefail
dir=/var/backups/avers
umask 077
mkdir -p "$(dirname "$dir")"
mkdir "$dir"
psql -X -v ON_ERROR_STOP=1 -d avers <<'SQL'
BEGIN;
CREATE TABLE "Payments" ("SubscriberId" int, "Year" int, "Tariff" numeric, "Amount" numeric);
CREATE TABLE "PaymentYearTotals" ("SubscriberId" int, "Year" int, "Charged" numeric, "Paid" numeric, "Unpaid" int);
INSERT INTO "Payments" VALUES (1, 2026, 100, 100), (1, 2026, 100, NULL);
INSERT INTO "PaymentYearTotals" VALUES (1, 2026, 200, 100, 1);
DO $$
DECLARE t text;
BEGIN
    FOREACH t IN ARRAY ARRAY['Users','Streets','Houses','Subscribers','PaymentOperations','Tickets',
        'IntercomTickets','SubscriberDocuments','HouseSchemeFiles','ChangeLog'] LOOP
        EXECUTE format('CREATE TABLE %I (id int)', t);
    END LOOP;
END $$;
CREATE SCHEMA finance_inbox;
CREATE SCHEMA finance;
CREATE TABLE finance_inbox."Snapshots" AS
SELECT 1 AS "Id", 'Test' AS "Organization", 202609 AS "Period", 'book'::bytea AS "Workbook",
       'data'::bytea AS "Data", upper(encode(sha256('book'), 'hex')) AS "SourceHash",
       upper(encode(sha256(convert_to('oek-v1|Test|202609|' ||
          upper(encode(sha256('data'), 'hex')), 'UTF8')), 'hex')) AS "Hash";
CREATE TABLE finance."Decisions" AS
SELECT 1 AS "SnapshotId", 'Test' AS "Organization", 202609 AS "Period", 1 AS "Sequence", 'preview' AS "Action";
COMMIT;
SQL

pg_dump -Fc avers > "$dir/avers-test.dump"
keys=var/lib/avers-server/keys
ca=var/lib/caddy/.local/share/caddy/pki/authorities/local
archive=$dir/avers-test-files.tar.gz
mkdir -p "$(dirname "/$keys")" "$(dirname "/$ca")"
# Не записывать тестовые файлы в уже существующие каталоги.
mkdir "/$keys" "/$ca"
expect_bad_archive() {
    local output
    if output=$(bash /tmp/avers-restore-check 2>&1); then
        echo "Негодный архив ключей прошёл проверку"
        exit 1
    fi
    grep -Fq 'ОШИБКА: архив ключей' <<< "$output"
}
expect_bad_archive
printf 'broken' > "$archive"
expect_bad_archive
printf 'test' > "/$ca/root.crt"
printf 'test' > "/$keys/key-test.xml"
tar -C / -czf "$archive" "$keys" "$ca"
expect_bad_archive
printf 'test' > "/$ca/root.key"
: > "/$keys/key-test.xml"
tar -C / -czf "$archive" "$keys" "$ca"
expect_bad_archive
printf 'test' > "/$keys/key-test.xml"
tar -C / -czf "$archive" "$keys" "$ca"
bash /tmp/avers-restore-check

psql -X -v ON_ERROR_STOP=1 -d avers <<'SQL'
UPDATE "PaymentYearTotals" SET "Paid" = "Paid" + 0.01;
UPDATE finance_inbox."Snapshots" SET "Workbook" = 'changed';
SQL
pg_dump -Fc avers > "$dir/avers-test.dump"
if output=$(bash /tmp/avers-restore-check); then
    echo "Повреждённая копия прошла проверку"
    exit 1
fi
echo "$output"
grep -Fq 'годовые итоги не совпадают' <<< "$output"
grep -Fq 'нарушена целостность финансовых реестров' <<< "$output"

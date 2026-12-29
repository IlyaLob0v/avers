#!/usr/bin/env bash
# Linux, local Oracle instance. No passwords in arguments, environment or generated files.
set -euo pipefail
umask 077
die() { printf 'СТОП: %s\n' "$*" >&2; exit 1; }
home=$(cd "$(dirname "$0")" && pwd)
mode=${1:-check}
[[ $mode == check || $mode == export ]] || die 'Режим check или export.'
[[ $(uname -s) == Linux ]] || die 'Запустите на Linux-сервере Oracle.'
[[ -n ${ORACLE_SID:-} && -z ${TWO_TASK:-} && -z ${LOCAL:-} ]] || die 'Нужен локальный ORACLE_SID без TWO_TASK и LOCAL.'
for tool in sqlplus expdp sha256sum df stat mktemp cmp awk sed grep; do
  command -v "$tool" >/dev/null || die "Не найден $tool. Проверьте окружение Oracle."
done
login=${2:-}
if [[ -z $login ]]; then read -r -p 'Выданный логин Oracle без пароля и @базы: ' login; fi
[[ $login =~ ^[a-zA-Z][a-zA-Z0-9_]*$ && $login != [sS][yY][sS] ]] || die 'Укажите только обычное имя пользователя Oracle.'
dir=${JACK_DIRECTORY:-DATA_PUMP_DIR}
[[ $dir =~ ^[A-Z][A-Z0-9_]*$ ]] || die 'Нужно имя каталога Oracle заглавными буквами.'
out=${3:-"$HOME/avers-export"}
[[ $out == /* && ! -L $out && $out != /tmp && $out != /tmp/* ]] || die 'Нужен абсолютный путь к закрытой папке вне /tmp.'
mkdir -p -m 700 -- "$out"
[[ -O $out && $(stat -c %a "$out") == 700 ]] || die 'Выберите собственную закрытую папку с правами 700.'
work=$(mktemp -d "$out/run_$(date +%Y%m%d_%H%M%S)_XXXXXX")
cd "$work"
cp "$home/probe.sql" probe.sql
echo "Локальный экземпляр: $ORACLE_SID. Пароль запрашивает SQL*Plus."
sqlplus -L "$login" @probe.sql "$dir" || die 'Не удалось прочитать параметры Oracle.'
[[ -s probe.txt ]] || die 'Нет результата SQL*Plus.'
field() { sed -n "s/^$1=//p" probe.txt; }
dbid=$(field dbid); scn=$(field scn); tables=$(field tables); mb=$(field mb); dp=$(field directory)
[[ $dbid =~ ^[1-9][0-9]*$ && $scn =~ ^[1-9][0-9]*$ && $tables =~ ^[1-9][0-9]*$ && $mb =~ ^[1-9][0-9]*$ ]] || die 'Нет данных JACK, DBID или SCN. Проверьте базу и доступ к представлениям.'
[[ $(field instance) == "$ORACLE_SID" ]] || die 'Имя экземпляра не совпадает с ORACLE_SID.'
[[ $dp == /* && -d $dp && -r $dp && -x $dp && ! -L $dp ]] || die "Каталог $dir не найден или недоступен на этом сервере."
[[ $(( 8#$(stat -c %a "$dp") & 7 )) == 0 ]] || die "Каталог $dir доступен посторонним. Попросите DBA выделить закрытый каталог."
free_mb() { LC_ALL=C df -Pk "$1" | awk 'END {print int($4/1024)}'; }
free=$(free_mb "$dp"); dest=$(free_mb "$out")
printf 'База %s, DBID %s, версия %s, кодировка %s. JACK: %s таблиц, %s МиБ.\n' "$(field db)" "$dbid" "$(field version)" "$(field charset)" "$tables" "$mb"
printf 'Свободно: Oracle %s МиБ, получатель %s МиБ.\n' "$free" "$dest"
need=$((mb + 1024))
reserve=$((need + 8192))
if [[ $(stat -c %d "$dp") == "$(stat -c %d "$out")" ]]; then reserve=$((reserve + need)); fi
((free >= reserve && dest >= need)) || die "Мало места. Для оценки нужно $reserve МиБ у Oracle и $need МиБ у получателя."
if [[ $mode == check ]]; then echo "Проверка пройдена. Дамп не создавался. Сведения для администратора: $work/probe.txt"; exit 0; fi
echo 'Сверьте DBID с администратором. Продолжайте только в согласованное окно без записи в JACK.'
read -r -p 'Для начала введите подтверждённый DBID, Enter — отмена: ' confirm
[[ $confirm == "$dbid" ]] || die 'DBID не подтверждён. Экспорт не запущен.'
base=jack_${work##*/}
[[ ! -e $dp/$base.dmp && ! -e $dp/$base.log ]] || die 'Имена файлов заняты.'
echo "Data Pump запросит пароль. SCN=$scn. Файлы в $dir: $base.dmp и $base.log"
rc=0
expdp "$login" SCHEMAS=JACK "DIRECTORY=$dir" "FLASHBACK_SCN=$scn" "DUMPFILE=$base.dmp" "LOGFILE=$base.log" || rc=$?
((rc == 0)) || die "Data Pump вернул $rc. Пакет не принят. Журнал: $dir/$base.log"
mkdir -m 700 package
for ext in dmp log; do
  src="$dp/$base.$ext"
  [[ -f $src && -r $src && -s $src && ! -L $src ]] || die "Нет доступа к готовому $base.$ext."
  cp -- "$src" "package/jack.$ext"
  cmp -s "$src" "package/jack.$ext" || die "Копия $ext не совпадает с оригиналом."
done
cd package
{ echo 'format=avers-jack-1'; echo 'schema=JACK'; grep -E '^(db|dbid|version|charset|time|scn|tables|mb)=' ../probe.txt; } > snapshot.txt
sha256sum jack.dmp jack.log snapshot.txt > SHA256SUMS.partial
mv SHA256SUMS.partial SHA256SUMS
echo "ГОТОВО. Передайте только папку $work/package по защищённому каналу."
echo 'Отдельно сообщите принимающему администратору DBID и SHA-256 списка:'
echo "DBID=$dbid"; sha256sum SHA256SUMS

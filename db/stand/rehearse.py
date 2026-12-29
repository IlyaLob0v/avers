"""Receive the JACK package on Windows/Linux. Run only on a dedicated Linux Docker host."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
FILES = ("jack.dmp", "jack.log", "snapshot.txt")
GIB = 1024 ** 3


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    result = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(4 * 1024 * 1024), b""):
            result.update(chunk)
    return result.hexdigest()


def verify(folder, checksum, dbid, destination=None):
    require(folder.is_dir() and not folder.is_symlink(), "Укажите папку package.")
    require({p.name for p in folder.iterdir()} == set(FILES) | {"SHA256SUMS"},
            "В package должны быть ровно jack.dmp, jack.log, snapshot.txt, SHA256SUMS.")
    for name in (*FILES, "SHA256SUMS"):
        p = folder / name
        require(not p.is_symlink() and p.is_file() and p.stat().st_size > 0, "Пустой файл или ссылка: " + name)
    control = folder / "SHA256SUMS"
    require(control.stat().st_size <= 1024 and (folder / "snapshot.txt").stat().st_size <= 4096,
            "Неверный размер контрольных данных.")
    manifest = control.read_bytes()
    require(re.fullmatch("[0-9a-fA-F]{64}", checksum or "") and hashlib.sha256(manifest).hexdigest() == checksum.lower(),
            "SHA-256 списка не совпадает. Запросите исходное значение у администратора.")
    lines = manifest.decode("ascii").splitlines()
    require(len(lines) == len(FILES), "Неполный список SHA256SUMS.")
    hashes = {}
    for name, line in zip(FILES, lines):
        require(re.fullmatch(r"[a-f0-9]{64} [ *]" + re.escape(name), line), "Неверная запись SHA256SUMS: " + name)
        hashes[name] = line[:64]
    snapshot = (folder / "snapshot.txt").read_bytes()
    require(hashlib.sha256(snapshot).hexdigest() == hashes["snapshot.txt"], "Не совпала сумма snapshot.txt")
    require(digest(folder / "jack.log") == hashes["jack.log"], "Не совпала сумма jack.log")
    fields = {}
    for line in snapshot.decode("ascii").splitlines():
        key, sep, value = line.partition("=")
        require(sep and key not in fields and value, "Повреждены сведения о снимке.")
        fields[key] = value
    require(set(fields) == set("format schema db dbid version charset time scn tables mb".split()) and
            fields["format"] == "avers-jack-1" and fields["schema"] == "JACK", "Неверная схема или версия комплекта.")
    for key in ("dbid", "scn", "tables", "mb"):
        require(re.fullmatch("[1-9][0-9]{0,20}", fields[key]), "Неверное поле " + key)
    require(fields["dbid"] == dbid, "DBID не совпадает. Проверьте источник с администратором.")
    target = folder / "jack.dmp"
    if destination:
        # Hash the actual staged copy. No untrusted scripts, paths or parameters go into Docker.
        with target.open("rb") as src, destination.open("xb") as dst:
            shutil.copyfileobj(src, dst, 4 * 1024 * 1024)
        target = destination
    require(digest(target) == hashes["jack.dmp"], "Дамп повреждён или скопирован не полностью.")
    print("Контроль пройден. JACK, DBID {dbid}, SCN {scn}, таблиц {tables}, МиБ {mb}.".format(**fields))
    return fields


def compose_config(project, compose, opts):
    config = json.loads(subprocess.check_output(compose + ["config", "--format", "json"], **opts))
    require(config.get("name") == project and config["networks"]["default"].get("internal") is True and
            set(config["services"]) == {"postgres", "oracle-legacy", "ora2pg"} and
            all(not s.get("ports") and not s.get("network_mode") for s in config["services"].values()),
            "Нет изоляции сети. Запуск отменён.")
    return config


def preflight(base, config, opts, prepare):
    def docker(*cmd):
        return subprocess.check_output(["docker", *cmd], text=True, **opts).strip()

    info = json.loads(docker("info", "--format", "{{json .}}"))
    require(info["OSType"] == "linux" and info["Architecture"] in ("x86_64", "amd64"),
            "Нужен Docker на Linux x86-64.")
    cpu, ram = info["NCPU"], info["MemTotal"] / GIB
    print(f"Docker Linux x86-64, процессоров {cpu}, память {ram:.1f} ГиБ. Сеть изолирована, порты закрыты.")
    root = Path(info["DockerRootDir"])
    work_free = shutil.disk_usage(base).free / GIB
    docker_free = shutil.disk_usage(root).free / GIB
    shared = base.stat().st_dev == root.stat().st_dev
    print(f"Свободно для работы {work_free:.1f} ГиБ, для Docker {docker_free:.1f} ГиБ. "
          + ("Один раздел, объёмы не складываются." if shared else "Разные разделы."))
    if cpu < 4 or ram < 15 or (work_free < 80 if shared else work_free < 40 or docker_free < 40):
        print("Ниже ориентира для полной репетиции. Проверьте ресурсы до получения JACK.")
    require(cpu >= 2 and ram >= 5 and min(work_free, docker_free) >= 12,
            "Для учебного запуска выделите хотя бы 2 процессора, 6 ГиБ памяти и 12 ГиБ свободного места.")
    require(not docker("ps", "-q"), "Есть работающие контейнеры. Выделите отдельный стенд, чужие службы не останавливайте.")
    missing = []
    for service in config["services"].values():
        image = service["image"]
        inspect = ["image", "inspect", "--format", "{{.Os}}/{{.Architecture}} {{.Id}}", image]
        if not docker("image", "ls", "--quiet", "--no-trunc", image):
            if not prepare:
                missing.append(image)
                continue
            subprocess.run(["docker", "pull", image], check=True, **opts)
        details = docker(*inspect)
        require(details.startswith("linux/amd64 "), "Неверная платформа образа " + image)
        print(image, details)
    if missing:
        print("Требуется загрузить:", ", ".join(missing))
    print("Проверка среды завершена. Для подтверждения нужен учебный прогон.")


def run_stand(args):
    require(sys.platform.startswith("linux"), "Стенд запускается на отдельном Linux-компьютере. На Windows используйте verify.")
    require(shutil.which("docker") and shutil.which("bash"), "Нужны Docker с Compose и Bash.")
    require(not any(os.environ.get(k) for k in ("DOCKER_HOST", "DOCKER_CONTEXT", "COMPOSE_FILE", "COMPOSE_ENV_FILES")),
            "Нужен локальный Docker без внешнего контекста и переопределений Compose.")
    ctx = subprocess.check_output(["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"], text=True)
    require(ctx.strip().startswith("unix:///"), "Разрешён только локальный сокет Docker.")
    demo = args.action != "trial"
    required = 12 * GIB if demo else 32 * GIB + (args.package / "jack.dmp").stat().st_size
    base = args.work.resolve()
    require(base.is_dir() and shutil.disk_usage(base).free >= required, "Проверьте рабочую папку и свободное место.")
    os.umask(0o077)
    project = "avers_pilot_" + secrets.token_hex(8)
    env = {k: os.environ[k] for k in ("HOME", "PATH", "LANG", "USER", "DOCKER_CONFIG") if k in os.environ}
    env.update(COMPOSE_PROJECT_NAME=project, AVERS_REHEARSAL="1", ORA_SCHEMA="JACK", PG_SCHEMA="legacy")
    compose = ["docker", "compose", "-f", "db/docker-compose.yml", "--profile", "legacy",
               "-f", "db/stand/isolated.yml", "--env-file"]
    if args.action in ("check", "prepare"):
        opts = dict(cwd=ROOT, env=env)
        config = compose_config(project, compose + [os.devnull], opts)
        preflight(base, config, opts, args.action == "prepare")
        if args.action == "check":
            return
        require(shutil.disk_usage(base).free >= required, "Недостаточно места после загрузки образов.")
    work = Path(tempfile.mkdtemp(prefix="avers-pilot-", dir=str(base)))
    print("Закрытая папка прогона:", work, flush=True)
    db = work / "db"
    dumps = db / "legacy/dumps"
    dumps.mkdir(parents=True)
    dumps.chmod(0o755)
    fields = None
    if not demo:
        fields = verify(args.package, args.checksum, args.dbid, dumps / "jack.dmp")
        (dumps / "jack.dmp").chmod(0o644)
        require(int(fields["mb"]) < 12288, "Объём схемы достиг 12 ГиБ. DBA должен проверить вместимость Oracle Free.")
    for item in ("stand/oracle", "stand/ora2pg", "migration/reconcile"):
        shutil.copytree(ROOT / "db" / item, db / item)
    for item in ("docker-compose.yml", "stand/stand.sh", "stand/isolated.yml"):
        shutil.copyfile(ROOT / "db" / item, db / item)
    # Only container-readable copies inside a 0700 parent. Allow PostgreSQL to read mounted SQL.
    for path in (db / "migration").rglob("*"):
        path.chmod(0o755 if path.is_dir() else 0o644)
    for path in (db / "stand").rglob("*"):
        path.chmod(0o755 if path.is_dir() else 0o644)
    (work / ".env").write_text("PG_PASSWORD=Pg9" + secrets.token_hex(12) + "\nORA_PASSWORD=Or9" +
                               secrets.token_hex(12) + "\n", encoding="ascii")
    compose.append(".env")
    opts = dict(cwd=work, env=env)
    config = compose_config(project, compose, opts)
    if not demo:
        for service in config["services"].values():
            subprocess.run(["docker", "image", "inspect", service["image"]], stdout=subprocess.DEVNULL,
                           check=True, **opts)
    report = work / "result.txt"
    report.write_text("Проект " + project + "\n", encoding="utf-8")
    def record(text):
        print(text, flush=True)
        with report.open("a", encoding="utf-8") as f:
            print(text, file=f)
    def step(name, command, sql=None):
        record("Начинаю " + name)
        start = time.monotonic()
        with (work / (name + ".log")).open("wb") as log:
            result = subprocess.run(command, input=sql.encode() if sql else None, stdout=log, stderr=subprocess.STDOUT,
                                    umask=0o022, **opts)
        record("{}: код {}, {:.1f} с".format(name, result.returncode, time.monotonic() - start))
        require(result.returncode == 0, "Не прошёл этап " + name + ". См. локальный журнал " + name + ".log")
    stand = ["bash", "db/stand/stand.sh"]
    if fields:
        record("JACK, DBID {dbid}, SCN {scn}, таблиц {tables}, МиБ {mb}.".format(**fields))
    try:
        step("up", stand + ["up"])
        sqlplus = compose + ["exec", "-T", "oracle-legacy", "bash", "-c", "sqlplus -s -L / as sysdba"]
        step("jobs-off", sqlplus, """whenever sqlerror exit failure
whenever oserror exit failure
alter session set container=FREEPDB1;
alter system set job_queue_processes=0 scope=memory;
declare n number;
begin
 select to_number(value) into n from v$parameter where name='job_queue_processes';
 if n <> 0 then raise_application_error(-20001,'Jobs enabled'); end if;
end;
/
exit success
""")
        if demo:
            step("selftest", stand + ["selftest"])
            require("САМОПРОВЕРКА ПРОЙДЕНА" in (work / "selftest.log").read_text(encoding="utf-8", errors="replace"),
                    "Не подтверждено окончание репетиции.")
            # Run the same inventory queries against the three synthetic tables.
            probe = (ROOT / "db/legacy/pilot/probe.sql").read_text(encoding="ascii")
            probe = probe.replace("owner='JACK'", "owner='AVERS_DEMO'").replace("&1", "AVERS_WORK")
            step("probe", sqlplus[:-1] + ["cd /dumps/oracle && sqlplus -s -L / as sysdba"],
                 "whenever sqlerror exit failure\nalter session set container=FREEPDB1;\n" + probe)
            require("tables=3" in (dumps / "oracle/probe.txt").read_text().splitlines(),
                    "Число учебных таблиц не подтверждено.")
        else:
            step("import", stand + ["import", "jack.dmp"])
            step("tables", sqlplus, """whenever sqlerror exit failure
alter session set container=FREEPDB1;
declare n number;
begin
 select count(*) into n from dba_tables where owner='JACK' and temporary='N' and nested='NO' and secondary='N' and table_name not like 'BIN$%%';
 if n <> %d then raise_application_error(-20002,'Table count mismatch'); end if;
end;
/
exit success
""" % int(fields["tables"]))
            for stage in ("accruals", "report", "schema", "data", "reconcile"):
                step(stage, stand + [stage] + (["false"] if stage == "reconcile" else []))
        record("Учебный прогон пройден." if demo else "Техническая сверка пройдена. Бухгалтерская приёмка и переключение не выполнялись.")
    finally:
        step("stop", compose + ["stop"])


def main():
    parser = argparse.ArgumentParser(description="Аверс: приём комплекта JACK и репетиция")
    parser.add_argument("action", choices=("verify", "check", "prepare", "selftest", "trial"))
    parser.add_argument("package", nargs="?", type=Path)
    parser.add_argument("--dbid")
    parser.add_argument("--checksum")
    parser.add_argument("--work", type=Path, default=Path.cwd())
    args = parser.parse_args()
    if args.action in ("verify", "trial"):
        require(args.package, "Укажите путь к папке package.")
        args.dbid = args.dbid or input("DBID от администратора: ").strip()
        args.checksum = args.checksum or input("SHA-256 списка от администратора: ").strip()
    else:
        require(not (args.package or args.dbid or args.checksum), "Для учебной проверки данные JACK не нужны.")
    if args.action == "verify":
        verify(args.package, args.checksum, args.dbid)
    else:
        run_stand(args)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError, EOFError, KeyError) as error:
        sys.exit("СТОП: " + str(error))

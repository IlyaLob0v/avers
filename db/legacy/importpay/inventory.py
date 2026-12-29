"""Read classic DBF field descriptors only. No driver, network, payment data or database."""
import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import struct
import sys


# Required source columns in DBTableModelDBFforImport.quGetSourceForImport, numbered from 1.
# Identical columns do not imply identical account mapping, period rules or bank.
GROUPS = {
    (1,): "INDEX LS DATA PER_PLAT N_OS N_KASS N_OPER N_KVIT SUMMA",
    (2, 3): "P10821 P10822 DOP P10823 P10824 NUMOPER IDNUMOPER IDNORDER DOCNUM PLATSUM",
    (4, 5, 17, 25): "LS DATA_PL GOD MES NOM_KV SUMMA5",
    (6, 10, 33): "LS IND DATE GOD MES N_KVIT SUMMA8",
    (7,): "LS DATE GOD MES N_KVIT SUMMA8",
    (8,): "LS DATA_PL GOD MES NOM_PL SUMMA",
    (9,): "LS DATE_PL GOD MES ORDER_ID SUMMA8",
    (11, 24, 30): "LS DATA_PL GOD MES ORDER_ID SUMMA5",
    (12,): "LS DATA_PL PERIOD NOM_KV SUMMA5",
    (13, 29): "LS DAT PERIOD IDEN SUMMA",
    (14, 21): "LS DAT PERIOD IDEN SUMM5",
    (15,): "LS DATA_PL GOD MES ORDER_ID SUMMA8",
    (16,): "LS DATE_PL PERIOD ORDER_ID ANTENNA",
    (18,): "LS DATE_PL GOD MES NOM_PL SUMMA",
    (19, 31): "LS DAT PERIOD IDEN SUMM6",
    (20,): "LS DAT PERIOD IDEN SUMM2",
    (22,): "LS DAT PERIOD IDEN SUMM8",
    (23,): "LS DAT PERIOD IDEN SUMM3",
    (26,): "LS DATA_PL GOD MES NOM_KV SUMMA8",
    (27,): "LS DATA_PL PERIOD NOM_KV SUMMA",
    (28,): "LS DATE MMGGGG ORDER_ID S_ANT",
    (32,): "LS DAT PERIOD IDEN SUMM1",
    (34,): "LS DAT PERIOD IDEN SUMM7",
    (35,): "LS DATA PER_PLAT N_OS N_KASS N_OPER N_KVIT SUMMA",
}


def inspect_header(stream, size):
    head = stream.read(32)
    if len(head) != 32:
        raise ValueError("неполный заголовок")
    if head[0] not in (0x03, 0x83, 0x8B):
        raise ValueError("неподдерживаемая версия DBF")
    rows, offset, width = struct.unpack_from("<IHH", head, 4)
    if offset < 65 or (offset - 33) % 32 or width < 2:
        raise ValueError("неверная длина заголовка или записи")
    if size - (offset + rows * width) not in (0, 1):
        raise ValueError("размер файла не согласуется с заголовком")
    fields = {}
    for _ in range((offset - 33) // 32):
        desc = stream.read(32)
        if len(desc) != 32 or desc[0] == 13:
            raise ValueError("нарушена граница заголовка")
        name = desc[:11].split(b"\0", 1)[0].upper()
        if not re.fullmatch(rb"[A-Z_][A-Z_0-9]{0,9}", name) or not desc[16] or name in fields:
            raise ValueError("неподдерживаемое или повторное поле")
        fields[name.decode("ascii")] = (desc[11], desc[16], desc[17])
    if stream.read(1) != b"\r" or 1 + sum(f[1] for f in fields.values()) != width:
        raise ValueError("неверное окончание заголовка или ширина полей")
    candidates = sorted(n for group, cols in GROUPS.items() if fields.keys() >= set(cols.split()) for n in group)
    signature = hashlib.sha256(repr((head[0], head[29], sorted(fields.items()))).encode()).hexdigest()[:16]
    return signature, tuple(candidates)


def linked(path):
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def load_rules(path):
    # Правила предприятия поставляются с локальным комплектом, отдельно от исходного кода.
    if not path.exists():
        return []
    if linked(path) or not path.is_file() or path.stat().st_size > 65536:
        raise ValueError("invalid rules")
    rules = json.loads(path.read_bytes())
    if not isinstance(rules, list) or not rules:
        raise ValueError("invalid rules")
    for row in rules:
        if not isinstance(row, list) or len(row) != 4:
            raise ValueError("invalid rule")
        folder, mode, marker, number = row
        if not (isinstance(folder, str) and re.fullmatch(r"[a-z0-9_]+(/[a-z0-9_]+)*", folder)
                and mode in ("prefix", "contains", "default") and isinstance(marker, str)
                and bool(marker) == (mode != "default") and type(number) is int and 1 <= number <= 35):
            raise ValueError("invalid rule")
    return rules


def routes_for(path, rules):
    # Не используем случайное совпадение в имени родительского каталога как маску файла.
    folders = "/" + path.absolute().parent.as_posix().casefold().strip("/") + "/"
    name = path.name.casefold()
    matches, defaults = {}, {}
    for folder, mode, marker, number in rules:
        if "/" + folder + "/" not in folders:
            continue
        if mode == "default":
            defaults.setdefault(folder, set()).add(number)
        elif (name.startswith(marker.casefold()) if mode == "prefix" else marker.casefold() in name):
            matches.setdefault(folder, set()).add(number)
    return tuple(sorted({n for f in matches.keys() | defaults.keys() for n in (matches.get(f) or defaults[f])}))


def inventory(root, rules=()):
    groups, problems = Counter(), Counter()

    def unreadable(_):
        problems["нет доступа к каталогу"] += 1

    if linked(root) or not root.is_dir():
        raise ValueError("укажите обычную локальную папку")
    for folder, dirs, names in os.walk(root, onerror=unreadable):
        for name in dirs.copy():
            try:
                if not linked(Path(folder) / name):
                    continue
                problems["пропущена ссылка на каталог"] += 1
            except OSError:
                unreadable(None)
            dirs.remove(name)
        for name in names:
            if not name.lower().endswith(".dbf"):
                continue
            path = Path(folder) / name
            try:
                if linked(path) or not path.is_file():
                    raise ValueError("пропущена ссылка или специальный файл")
                with path.open("rb", buffering=0) as stream:
                    signature, candidates = inspect_header(stream, os.fstat(stream.fileno()).st_size)
                    groups[signature, candidates, routes_for(path, rules)] += 1
            except OSError:
                problems["файл недоступен"] += 1
            except ValueError as error:
                problems[str(error)] += 1
    return groups, problems


def main():
    parser = argparse.ArgumentParser(description="Аверс. Инвентаризация заголовков DBF без импорта")
    parser.add_argument("folder", type=Path)
    try:
        rules = load_rules(Path(__file__).with_name("routes.local.json"))
    except (OSError, ValueError, RecursionError):
        sys.exit("Ошибка правил ImportPay. Распакуйте проверенный комплект заново.")
    try:
        groups, problems = inventory(parser.parse_args().folder, rules)
    except (OSError, ValueError):
        sys.exit("Не удалось открыть папку. Проверьте путь и права.")
    print("Проверены только заголовки DBF. Суммы, записи и назначение полей не проверялись.")
    print(f"Прочитано файлов: {groups.total()}. Вариантов структуры: {len({key[0] for key in groups})}.")
    if not rules:
        print("Проверены только поля. Локальные правила имён не подключены.")
    conflicts = 0
    for (signature, candidates, routes), count in sorted(groups.items()):
        status = "нет соответствий" if not candidates else "возможные шаблоны " + ", ".join(map(str, candidates))
        if routes:
            status += "   по имени " + ", ".join(map(str, routes))
            if len(routes) > 1 or routes[0] not in candidates:
                status += "   ПРОВЕРИТЬ: несколько правил" if len(routes) > 1 else "   ПРОВЕРИТЬ: не хватает полей"
                conflicts += count
        elif rules:
            status += "   нет правила имени"
        print(f"{signature}   файлов {count}   {status}")
    for issue, count in sorted(problems.items()):
        print(f"Пропущено: {count} — {issue}")
    if not groups or problems or conflicts or any(not ids for _, ids, _ in groups):
        sys.exit(2)


if __name__ == "__main__":
    main()

from copy import copy
from openpyxl.styles import PatternFill
import os
import re
import sys
import tempfile
from pathlib import Path

import openpyxl
from openpyxl.cell.cell import ILLEGAL_CHARACTERS_RE
from openpyxl.comments import Comment
from openpyxl.utils import get_column_letter

TEMPLATE = Path(__file__).with_name("kam.xlsx")
GROUPS = {7: 10, 11: 15, 16: 20, 21: 26, 27: 30, 31: 34, 35: 38, 39: 43}
ROWS = {}
for group, (start, end) in zip(("A1.", "A2.", "A3.", "A4.", "A5.", "A6.", "B", "C"), GROUPS.items()):
    for offset in range(1, end - start + 1):
        ROWS[group + str(offset)] = start + offset


def save(book, path):
    with tempfile.NamedTemporaryFile(dir=path.parent, suffix=".xlsx", delete=False) as tmp:
        name = Path(tmp.name)
    try:
        book.save(name)
        os.replace(name, path)
    finally:
        name.unlink(missing_ok=True)


def excel_score(code, status, scores):
    maximum = 1 if code in ("A1.3", "A3.4") else 2
    if status == "Неприменимо":
        return maximum, "Автоматически выставлен максимум. Требуется проверить применимость."
    if status == "Не удалось оценить":
        return min(1, int(scores.get(code, 0))), "Требует перепроверки. Предварительная оценка по контексту."
    if status == "Требуется проверка":
        return 1, "Автоматически выставлен 1 балл. Требуется ручная проверка."
    if code in scores:
        return int(scores[code]), ""
    if status == "Выполнено":
        return maximum, ""
    if status == "Не выполнено":
        return 0, ""
    if status == "Частично выполнено":
        return 1, ""
    return 1, "Исходный балл отсутствует. Требуется проверить резервную оценку."


def export(text, path, audio, original_name=None):
    rows = {}
    for line in ILLEGAL_CHARACTERS_RE.sub("", text).splitlines():
        fields = [v.strip() for v in line.strip().strip("|").split("|", 3)]
        if len(fields) == 4 and fields[0] in ROWS:
            rows[fields[0]] = fields[2], fields[3].replace(r"\|", "|")
    if rows.keys() != ROWS.keys():
        raise ValueError("Нужны все 29 строк чек-листа, включая пропуски.")
    scores = dict(re.findall(r"(?m)^- (\S+) .* — ([012])\s*$", text))
    source_name = original_name or path.name
    key = source_name.split(".analysis-")[0]
    ratings = {code: excel_score(code, status, scores) for code, (status, _) in rows.items()}
    flagged = any(note for _, note in ratings.values())
    template = openpyxl.load_workbook(TEMPLATE)
    source = template.active

    def write(book, col):
        sheet = book["Чек-лист КАМ"]
        letter = get_column_letter(col)
        sheet.column_dimensions[letter].width = source.column_dimensions["B"].width
        for i in range(1, 46):
            cell = sheet.cell(i, col)
            cell._style = copy(source.cell(i, 2)._style)
            if i not in (2, 3, 5):
                cell.value = None
                cell.comment = None
        manager = re.search(r"моп[ _-]*(\d+)", audio, re.I)
        if manager and not sheet.cell(2, col).value:
            sheet.cell(2, col).value = "МОП-" + manager[1]
        title = sheet.cell(4, col)
        title.value = audio
        title.data_type = "s"
        title.comment = Comment(key, "ID")
        sheet.cell(1, col).value = "Итоговый *" if flagged else "Итоговый"
        for code, i in ROWS.items():
            status, reason = rows[code]
            cell = sheet.cell(i, col)
            cell.value, note = ratings[code]
            if reason.startswith("Ручная оценка пропущена.") and "Исходный статус Qwen: Не удалось оценить." in reason:
                note = "Требует перепроверки. Пропущена обязательная ручная оценка."
            if note:
                reason = f"{note}\n{reason}"
                cell.fill = PatternFill("solid", fgColor="FFFFDAB9")
                cell.number_format = '0" *"'
            cell.comment = Comment(f"{code} · {status}\n{reason}"[:32000], "Анализ")
            cell.comment.width, cell.comment.height = 420, 160
        for start, end in GROUPS.items():
            span = f"{letter}{start+1}:{letter}{end}"
            fn = "SUM" if start < 35 else "AVERAGE"
            sheet.cell(start, col).value = f'=IF(COUNT({span}),{fn}({span}),"")'
        cells = ",".join(f"{letter}{i}" for i in GROUPS)
        limits = {ROWS[code]: 1 for code in ("A1.3", "A3.4")}
        counted = [i for i in ROWS.values() if i < 35] + [35, 39]
        maximum = "+".join(f"COUNT({letter}{i})*{limits.get(i, 2)}" for i in counted)
        sheet.cell(44, col).value = f'=SUM({cells})'
        sheet.cell(45, col).value = f'=IFERROR({letter}44/({maximum}),0)'
        sheet.cell(45, col).number_format = "0.0%"

    path.parent.mkdir(parents=True, exist_ok=True)
    individual = openpyxl.load_workbook(TEMPLATE)
    write(individual, 2)
    save(individual, path)
    summary = path.with_name("Сводка.xlsx")
    book = openpyxl.load_workbook(summary) if summary.exists() else template
    sheet = book["Чек-лист КАМ"]
    col = next((c.column for c in sheet[4][1:] if c.comment and c.comment.text == key),
               sheet.max_column + 1 if sheet["B4"].value else 2)
    write(book, col)
    try:
        save(book, summary)
    except PermissionError as exc:
        raise PermissionError(f"Отдельный отчёт сохранён. Закройте {summary} и повторите экспорт.") from exc


if __name__ == "__main__":
    for stream in (sys.stdin, sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8", errors="replace")
    target = Path(sys.argv[1])
    export(sys.stdin.read().lstrip("\ufeff"), target, sys.argv[2], sys.argv[3] if len(sys.argv) > 3 else None)
    print(target)

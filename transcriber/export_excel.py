import sys
import os
import openpyxl
from openpyxl.cell.cell import ILLEGAL_CHARACTERS_RE
from openpyxl.styles import Font, PatternFill, Alignment, Border, Side

# Force UTF-8 across stdin, stdout, and stderr on Windows
sys.stdin.reconfigure(encoding='utf-8', errors='replace')
sys.stdout.reconfigure(encoding='utf-8', errors='replace')
sys.stderr.reconfigure(encoding='utf-8', errors='replace')


def clean_excel_text(value: str) -> str:
    return ILLEGAL_CHARACTERS_RE.sub("", value)


def parse_markdown_table(text: str) -> list[list[str]]:
    rows = []
    for line in text.strip().splitlines():
        line = line.strip()
        if not line or '|' not in line:
            continue

        stripped = line.replace('|', '').replace('-', '').replace(':', '').strip()
        if not stripped:
            continue

        if line.startswith('|'):
            line = line[1:]
        if line.endswith('|'):
            line = line[:-1]

        cells = [clean_excel_text(cell.strip()) for cell in line.split('|')]
        rows.append(cells)
    return rows


def export_to_excel(markdown_text: str, xlsx_path: str) -> str:
    rows = parse_markdown_table(markdown_text)
    if not rows:
        raise ValueError("В отчёте не найдена таблица Markdown.")

    wb = openpyxl.Workbook()
    ws = wb.active
    ws.title = "Анализ звонка"

    header_font = Font(bold=True, color="FFFFFF")
    header_fill = PatternFill(start_color="2F5597", end_color="2F5597", fill_type="solid")
    thin_side = Side(border_style="thin", color="D9D9D9")
    cell_border = Border(left=thin_side, right=thin_side, top=thin_side, bottom=thin_side)

    status_fills = {
        "выполнено": PatternFill(start_color="E2EFDA", end_color="E2EFDA", fill_type="solid"),
        "не выполнено": PatternFill(start_color="FCE4D6", end_color="FCE4D6", fill_type="solid"),
        "не удалось оценить": PatternFill(start_color="FFF2CC", end_color="FFF2CC", fill_type="solid"),
        "неприменимо": PatternFill(start_color="F2F2F2", end_color="F2F2F2", fill_type="solid"),
    }

    for row_idx, row_data in enumerate(rows, start=1):
        for col_idx, value in enumerate(row_data, start=1):
            cell = ws.cell(row=row_idx, column=col_idx, value=value)
            cell.border = cell_border
            cell.alignment = Alignment(wrap_text=True, vertical="top")

            if row_idx == 1:
                cell.font = header_font
                cell.fill = header_fill
                cell.alignment = Alignment(wrap_text=True, vertical="center", horizontal="center")
            elif col_idx == 3:  # Колонка "Статус"
                status_key = value.lower().strip()
                if status_key in status_fills:
                    cell.fill = status_fills[status_key]

    col_widths = {
        'A': 10,  # Код
        'B': 45,  # Критерий
        'C': 22,  # Статус
        'D': 85,  # Основание / действие
    }
    for col_letter, width in col_widths.items():
        ws.column_dimensions[col_letter].width = width

    ws.freeze_panes = "A2"

    os.makedirs(os.path.dirname(os.path.abspath(xlsx_path)), exist_ok=True)
    wb.save(xlsx_path)
    return xlsx_path


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print("Usage: python export_excel.py <output_xlsx_path>", file=sys.stderr)
        sys.exit(1)

    try:
        raw_text = sys.stdin.read()
        out_path = export_to_excel(raw_text, sys.argv[1])
        print(out_path)
    except Exception as exc:
        print(f"Excel export error: {exc}", file=sys.stderr)
        sys.exit(1)


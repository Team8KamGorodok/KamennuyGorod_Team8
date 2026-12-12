using System.Text.RegularExpressions;

namespace KamGorodPrototype;

public partial class ReviewForm : UserControl
{
    private sealed record Criterion(string Code, string Name, string Status, string Evidence, bool Manual);
    private static readonly HashSet<string> ManualCodes = ["C2", "C3", "C4"];
    public string OutputPath => outputFile.Text;

    public ReviewForm()
    {
        InitializeComponent();
        SetupResizableDetails();
        WorkspaceTheme.StylePicker(calls);
        _grid.DefaultCellStyle.BackColor = WorkspaceTheme.Surface;
        _grid.DefaultCellStyle.ForeColor = WorkspaceTheme.Text;
        _grid.EditingControlShowing += (_, e) => {
            if (e.Control is ComboBox editor) WorkspaceTheme.StylePicker(editor);
        };
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(48, 56, 75);
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(48, 56, 75);
        _grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _grid.ColumnHeadersHeight = 45;
        _grid.DefaultCellStyle.SelectionBackColor = WorkspaceTheme.Selection;
        _grid.DefaultCellStyle.SelectionForeColor = WorkspaceTheme.Text;
        _grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _grid.DefaultCellStyle.Padding = new Padding(4);
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
        _grid.GridColor = Color.FromArgb(212, 219, 229);
        _grid.BorderStyle = BorderStyle.None;
        _grid.BackgroundColor = WorkspaceTheme.Surface;
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(238, 242, 247);
        _grid.EditMode = DataGridViewEditMode.EditOnEnter;
    }

    private sealed class Call(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; set; } = path;
        public string Original { get; set; } = path;
        public string Report = "";
        public string State = "В очереди";
        public string? Error;
        public bool Ready, CustomPath, Saved;
        public Dictionary<string, string> Edits = new();
        public override string ToString() => $"{Name}   ·   {State}";
    }

    private readonly Dictionary<string, string> rules = new();
    private readonly CancellationToken lifetime;
    private Call[] batch = [];
    private Call? active;
    private bool running = true, exporting, refreshing;

    public ReviewForm((string Name, string Json)[] items, string checklist, CancellationToken token) : this()
    {
        lifetime = token;
        batch = items.Select(i => new Call(i.Name, Path.ChangeExtension(i.Json, ".xlsx"))).ToArray();
        foreach (Match m in Regex.Matches(checklist, @"(?m)^((?:A\d\.\d+|[BC]\d+)) — ([^\r\n]+)"))
            rules[m.Groups[1].Value] = m.Groups[2].Value.Trim();
        calls.Items.AddRange(batch.Select(c => c.ToString()).ToArray());
        calls.SelectedIndexChanged += (_, _) => {
            if (calls.SelectedIndex < 0) return;
            var next = batch[calls.SelectedIndex];
            if (next == active) return;
            _grid.EndEdit();
            active = next;
            _grid.Rows.Clear();
            foreach (var pair in rules.OrderByDescending(x => ManualCodes.Contains(x.Key))) {
                var key = pair.Key;
                var name = pair.Value.Split('.')[0];
                var row = _grid.Rows[_grid.Rows.Add(key, (ManualCodes.Contains(key) ? "★ " : "") + name,
                    "Анализируется", next.Edits.GetValueOrDefault(key, "—"), "—")];
                if (ManualCodes.Contains(key)) row.DefaultCellStyle.BackColor = Color.FromArgb(255, 243, 210);
                if (key is "A1.3" or "A3.4") ((DataGridViewComboBoxCell)row.Cells[3]).Items.Remove("2");
            }
            RenderCall();
        };
        _grid.CurrentCellDirtyStateChanged += (_, _) => {
            if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, e) => {
            if (refreshing || e.ColumnIndex != 3 || e.RowIndex < 0 || active == null) return;
            var row = _grid.Rows[e.RowIndex];
            if (row.Tag is not Criterion c) return;
            active.Edits[c.Code] = row.Cells[3].Value as string ?? "—";
            active.Saved = false;
            if (active.Ready) SetState(active, "Ожидает сохранения");
        };
        _grid.CurrentCellChanged += (_, _) => ShowDetails();
        calls.SelectedIndex = 0;
        calls.SelectionChangeCommitted += (_, _) => CallSelected?.Invoke(calls.SelectedIndex);
    }

    private void SetState(Call call, string state)
    {
        call.State = state;
        int index = Array.IndexOf(batch, call);
        calls.Items[index] = call.ToString();
    }

    public void StartCall(int index) => SetState(batch[index], "Анализируется");

    public void UpdateCall(int index, string report)
    {
        var call = batch[index];
        call.Report = report;
        SetState(call, $"Анализируется · {Regex.Matches(report, @"(?m)^[ABC]\d").Count}/29");
        if (active == call) RenderCall();
    }

    public void FinishCall(int index, string report, string path)
    {
        var call = batch[index];
        call.Report = report;
        call.Original = path;
        if (!call.CustomPath) call.Path = path;
        call.Ready = true;
        SetState(call, "Готов к проверке");
        if (active == call) RenderCall();
    }


    public void FailCall(int index, string error)
    {
        batch[index].Error = error;
        SetState(batch[index], "Ошибка анализа");
        if (active == batch[index]) RenderCall();
    }

    public bool HasUnsaved => batch.Any(c => !c.Saved && (c.Ready || c.Edits.Count > 0));
    public bool IsExporting => exporting;
    public event Action<int>? CallSelected;

    public void SelectCall(int index)
    {
        if (!exporting && index >= 0 && index < batch.Length) calls.SelectedIndex = index;
    }

    public void StopPendingCalls()
    {
        foreach (var call in batch.Where(c => !c.Ready && c.Error == null)) {
            call.Error = "Остановлено";
            SetState(call, call.Error);
        }
        RenderCall();
    }

    public void BatchFinished()
    {
        running = false;
        saveAll.Enabled = !exporting && batch.Any(c => c.Ready);
    }

    private void RenderCall()
    {
        if (active == null) return;
        refreshing = true;
        var scores = Regex.Matches(active.Report, @"(?m)^- (\S+) .* — ([012])\s*$")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var facts = Regex.Matches(active.Report, @"(?m)^([ABC]\d+(?:\.\d+)?) \| ([^|\r\n]+) \| ([^|\r\n]+) \| ([^\r\n]*)")
            .ToDictionary(m => m.Groups[1].Value);
        foreach (DataGridViewRow row in _grid.Rows) {
            string key = (string)row.Cells[0].Value;
            facts.TryGetValue(key, out var m);
            string state = m?.Groups[3].Value.Trim() ?? (active.Error switch { null => "Анализируется", "Остановлено" => "Остановлено", _ => "Ошибка анализа" });
            row.Tag = new Criterion(key, rules[key].Split('.')[0], state,
                m?.Groups[4].Value.Replace("\\|", "|") ?? active.Error ?? "", ManualCodes.Contains(key));
            row.Cells[2].Value = state == "Не удалось оценить" ? "Требует перепроверки" : state;
            row.Cells[2].Style.BackColor = state is "Неприменимо" or "Требуется проверка" or "Не удалось оценить" ? Color.FromArgb(255, 216, 181) : Color.Empty;
            row.Cells[2].ToolTipText = state;
            row.Cells[4].Value = scores.GetValueOrDefault(key, "—");
        }
        outputFile.Text = active.Path;
        save.Enabled = active.Ready && !exporting;
        refreshing = false;
        ShowDetails();
    }

    private void ShowDetails()
    {
        if (_grid.CurrentRow?.Tag is not Criterion c) {
            details.Clear();
            reviewRequest.Clear();
            return;
        }
        details.Text = $"{c.Code} · {c.Name}\n\n{Explain(c)}";
        if (c.Status == "Не удалось оценить") {
            reviewRequest.Text = "Требует перепроверки.\n\n" + ReviewRequest(c);
            return;
        }
        reviewRequest.Text = (c.Status == "Неприменимо"
            ? "Требуется перепроверить, была ли возможность выполнить действие.\n\n" : "") + ReviewRequest(c);
    }

    private static string ReviewRequest(Criterion c)
    {
        string question = c.Code switch {
            "A1.1" => "уточнили ли общую численность педагогов. Число участников конкретного курса может быть меньше штатного состава.",
            "A1.2" => "назван ли годовой оборот организации. Бюджет на обучение отражает только одну статью расходов.",
            "A1.3" => "выяснил ли менеджер, кто обычно оплачивает обучение и как проходит оплата.",
            "A2.1" => "можно ли по словам клиента определить другого поставщика обучения. Для фразы «этим пользовались» важна предыдущая реплика.",
            "A2.2" => "к какому поставщику относятся причины выбора и названные темы обучения.",
            "A2.3" => "обучаются ли педагоги в ИРО и, если да, выяснены ли условия оплаты.",
            "A2.4" => "назвал ли клиент условия или направления, при которых готов рассмотреть сотрудничество.",
            "A3.1" => "связал ли менеджер слова поддержки с конкретным сомнением клиента. Короткое «поняла» может быть обычной реакцией слушателя.",
            "A3.2" => "помог ли вопрос менеджера раскрыть причину возражения или условия, при которых клиент изменит решение.",
            "A3.3" => "отвечает ли аргумент менеджера на препятствие, которое назвал клиент.",
            "A3.4" => "предложил ли менеджер конкретный следующий шаг, который помогает снять возражение.",
            "A4.1" => "сколько человек планируют обучить и какие программы им нужны. Для полного зачёта важны обе части.",
            "A4.2" => "чьи интересы обсуждались и удалось ли выяснить потребность лица, принимающего решение.",
            "A4.3" => "обсуждалась ли потребность именно в обучении по безопасности и как отреагировал клиент.",
            "A4.4" => "для каких узких специалистов уточняли потребность и какое обучение им требуется.",
            "A4.5" => "выяснил ли менеджер актуальность профессиональной переподготовки для клиента.",
            "A5.1" => "объяснил ли менеджер, какую пользу конкретному клиенту дадут условия предложения.",
            "A5.2" => "рассказал ли менеджер о сотрудничестве с РИНО или возможности обучения через Сколково.",
            "A5.3" => "прозвучали ли предложение сотрудничества и объяснение выгоды для клиента.",
            "A6.1" => "связал ли менеджер цену, срок или другое условие с предложением принять решение о сделке.",
            "A6.2" => "обсуждались ли условия оплаты конкретного предложения, например предоплата или рассрочка. Общий вопрос об источнике средств относится к A1.3.",
            "A6.3" => "понятно ли из разговора, кто выполнит следующее действие и в какой срок.",
            "B1" => "как менеджер отреагировал на слова клиента и уточнил ли, верно ли понял его потребность.",
            "B2" => "есть ли два отдельных обращения к ЛПР по имени. Упоминание имени при разговоре с секретарём само по себе не является обращением.",
            "B3" => "назван ли актуальный повод звонка. Ссылка только на предыдущий контакт даёт основание для частичной оценки.",
            "C1" => "есть ли приветствие и прощание менеджера и полностью ли записаны начало и конец разговора.",
            "C2" => "насколько разборчива и грамотна речь менеджера. Ошибки распознавания могут исказить формулировки.",
            "C3" => "мешали ли паузы разговору. Ожидание соединения и поиск информации могут объяснять длительное молчание.",
            "C4" => "сохранял ли менеджер доброжелательную интонацию, особенно после отказа или возражения.",
            _ => "соответствует ли оценка критерию."
        };
        string source = c.Manual ? " по аудиозаписи" : "";
        return $"Требуется проверить{source}, {question}";
    }

    private static string Explain(Criterion c)
    {
        if (c.Status == "Анализируется") return "Анализируется. Основания появятся после обработки критерия.";
        string reason = c.Status switch {
            "Выполнено" => "Модель сочла действие подтверждённым. Для полного балла важны все условия критерия.",
            "Частично выполнено" => "Модель нашла подтверждение только части условия.",
            "Не выполнено" => "По оценке модели возможность была, а требуемое действие пропущено.",
            "Неприменимо" => "Модель сочла, что ситуации или возможности действовать не было. Если возможность была и действие пропущено, подходит 0.",
            "Не удалось оценить" => "Данных для однозначной оценки недостаточно.",
            _ => "Для решения требуется ручная проверка."
        };
        if (c.Status == "Не удалось оценить")
            return $"Требует перепроверки. {c.Evidence}\n\n0 — сведений нет, только общие слова или одно неоднозначное предложение. 1 — конкретные сведения либо минимум два разных связанных предложения. Максимум автоматической оценки — 1.";
        string scale = c.Code is "A1.3" or "A3.4" ? "1 — выполнено." : "1 — частично выполнено. 2 — выполнено.";
        string evidence = string.IsNullOrWhiteSpace(c.Evidence) ? "" : $"\n\nОснование в отчёте\n{c.Evidence}";
        return $"{c.Status} · {reason}{evidence}\n\n0 — действие пропущено при наличии возможности. {scale}";
    }

    private void ChooseFile(object? sender, EventArgs e)
    {
            using var dialog = new SaveFileDialog { Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = Path.GetFileName(OutputPath), InitialDirectory = Path.GetDirectoryName(OutputPath),
                DefaultExt = "xlsx", AddExtension = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (string.Equals(Path.GetFileName(dialog.FileName), "Сводка.xlsx", StringComparison.OrdinalIgnoreCase)) {
                MessageBox.Show(this, "Выберите имя, отличное от Сводка.xlsx.");
                return;
            }
        if (active == null) return;
        active.Path = outputFile.Text = dialog.FileName;
        active.CustomPath = true;
        active.Saved = false;
    }

    private async void SaveReview(object? sender, EventArgs e)
    {
        bool all = sender == saveAll;
        if (exporting || (all && running)) return;
        _grid.EndEdit();
        var targets = batch.Where(c => c.Ready && (all || c == active)).ToArray();
        if (targets.Length == 0) return;
        if (targets.Select(c => c.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length) {
            MessageBox.Show(this, "Для нескольких звонков выбран один файл. Укажите разные имена отчётов.");
            return;
        }
        int skipped = targets.Sum(c => ManualCodes.Count(key => c.Edits.GetValueOrDefault(key) is null or "—"));
        if (skipped > 0 && MessageBox.Show(this, $"Пропущено обязательных оценок: {skipped}. Сохранить их с баллом 0?",
            "Ручная проверка", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        int selected = calls.SelectedIndex;
        var errors = new List<string>();
        exporting = true;
        saveAll.Enabled = save.Enabled = choose.Enabled = calls.Enabled = _grid.Enabled = false;
        try {
            for (int i = 0; i < targets.Length; i++) {
                var call = targets[i];
                if (all) saveAll.Text = $"Сохранение {i + 1}/{targets.Length}";
                try {
                    calls.SelectedIndex = Array.IndexOf(batch, call);
                    var result = await MainForm.ExportToExcelAsync(ApplyScores(call.Report), call.Path,
                        call.Name, Path.GetFileName(call.Original), lifetime);
                    if (lifetime.IsCancellationRequested) return;
                    if (string.IsNullOrEmpty(result)) throw new IOException("Экспорт Excel недоступен");
                    call.Saved = true;
                    SetState(call, "Excel сохранён");
                }
                catch (Exception ex) {
                    if (lifetime.IsCancellationRequested) return;
                    call.Saved = false;
                    SetState(call, "Ошибка экспорта");
                    errors.Add($"{call.Name} — {ex.Message}");
                }
            }
        }
        finally {
            exporting = false;
            if (!IsDisposed && !lifetime.IsCancellationRequested) {
                calls.SelectedIndex = selected;
                choose.Enabled = calls.Enabled = _grid.Enabled = true;
                save.Enabled = active?.Ready == true;
                saveAll.Text = "Сохранить всё";
                saveAll.Enabled = !running && batch.Any(c => c.Ready);
            }
        }
        if (all || errors.Count > 0) {
            string summary = $"Сохранено отчётов: {targets.Length - errors.Count} из {targets.Length}.";
            if (all && targets.Length < batch.Length)
                summary += $"\nПропущено из-за ошибки или остановки: {batch.Length - targets.Length}.";
            MessageBox.Show(this, summary + "\n" + string.Join("\n", errors), "Экспорт Excel");
        }
    }

    public string ApplyScores(string report)
    {
        foreach (DataGridViewRow row in _grid.Rows) {
            if (row.Tag is not Criterion c) continue;
            var value = row.Cells[3].Value as string;
            if (value is null or "—") {
                if (!c.Manual) continue;
                value = "0";
            }
            int maximum = c.Code is "A1.3" or "A3.4" ? 1 : 2;
            string status = value == "0" ? "Не выполнено" : int.Parse(value) == maximum ? "Выполнено" : "Частично выполнено";
            string evidence = Equals(row.Cells[3].Value, "—") ? "Ручная оценка пропущена." : "Ручная оценка.";
            evidence += $" Исходный статус Qwen: {c.Status}. {c.Evidence}";
            string codePattern = Regex.Escape(c.Code);
            report = Regex.Replace(report, $@"(?m)^{codePattern} \| [^\r\n]*", _ => $"{c.Code} | {c.Name} | {status} | {evidence}");
            string scoreLine = $"- {c.Code} {c.Name} — {value}";
            string scorePattern = $@"(?m)^- {codePattern} [^\r\n]*";
            report = Regex.IsMatch(report, scorePattern)
                ? Regex.Replace(report, scorePattern, _ => scoreLine)
                : report.TrimEnd() + Environment.NewLine + scoreLine + Environment.NewLine;
        }
        return report;
    }
    private void SetupResizableDetails()
    {
        int gap = details.Top - _grid.Bottom; // 12px in designer
        if (gap < 4) gap = 10;

        var splitter = new Panel
        {
            Location = new Point(_grid.Left, _grid.Bottom + 2),
            Size = new Size(_grid.Width, Math.Max(6, gap - 4)),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            Cursor = Cursors.SizeNS,
            BackColor = Color.Transparent
        };

        // Draw a subtle centered grab handle so the user sees it can be dragged
        splitter.Paint += (_, e) =>
        {
            int w = 44 * DeviceDpi / 96;
            int h = Math.Max(2, 2 * DeviceDpi / 96);
            int x = (splitter.Width - w) / 2;
            int y = (splitter.Height - h) / 2;
            using var brush = new SolidBrush(Color.FromArgb(165, 176, 192));
            e.Graphics.FillRectangle(brush, x, y, w, h);
        };

        Controls.Add(splitter);
        splitter.BringToFront();

        bool dragging = false;
        int dragStartY = 0;
        int startDetailsTop = 0;
        int startDetailsHeight = 0;
        int startGridHeight = 0;

        splitter.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            dragStartY = Cursor.Position.Y;
            startDetailsTop = details.Top;
            startDetailsHeight = details.Height;
            startGridHeight = _grid.Height;
            splitter.Capture = true;
        };

        splitter.MouseMove += (_, _) =>
        {
            if (!dragging) return;

            int minGridHeight = 160 * DeviceDpi / 96;
            int minDetailsHeight = 90 * DeviceDpi / 96;

            // Positive delta = mouse moved UP (make details taller, grid shorter)
            int delta = dragStartY - Cursor.Position.Y;

            int maxUp = startGridHeight - minGridHeight;
            int maxDown = startDetailsHeight - minDetailsHeight;
            delta = Math.Clamp(delta, -maxDown, maxUp);

            SuspendLayout();
            _grid.Height = startGridHeight - delta;
            splitter.Top = _grid.Bottom + 2;

            int newTop = startDetailsTop - delta;
            int newHeight = startDetailsHeight + delta;
            details.SetBounds(details.Left, newTop, details.Width, newHeight);
            reviewRequest.SetBounds(reviewRequest.Left, newTop, reviewRequest.Width, newHeight);
            ResumeLayout();
        };

        splitter.MouseUp += (_, _) =>
        {
            dragging = false;
            splitter.Capture = false;
        };
    }
}

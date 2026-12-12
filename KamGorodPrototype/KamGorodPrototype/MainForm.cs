using KamGorodPrototype.Models;
using KamGorodPrototype.Services;
using System.Diagnostics;
using System.Text;


namespace KamGorodPrototype
{
    public partial class MainForm : Form{
        private static readonly string[] SupportedExtensions ={
            ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".flac",
            ".wma", ".amr", ".webm", ".mp4", ".mkv"
        };

        private readonly List<AudioFileItem> _files = new();
        private readonly Dictionary<AudioFileItem, ListViewItem> _rows = new();
        private readonly PythonTranscriber? _transcriber;
        private bool _loadingQwen;
        private QwenServer? _qwenServer;
        private readonly CancellationTokenSource _qwenLifetime = new();
        private bool _qwenReady;
        private bool _analysisRunning;
        private readonly List<AudioFileItem> _pendingAnalysis = new();
        private readonly Queue<string> _logHistory = new();
        private Form? _logWindow;
        private TextBox? _logText;
        private DateTime _lastLogUtc;
        private CancellationTokenSource? _cts;
        private CancellationTokenSource? _analysisCts;
        private bool _closeAfterRun;

        private bool IsRunning => _cts != null;

        private string SelectedModel => PythonTranscriber.DefaultModel;

        private readonly List<(ReviewForm View, AudioFileItem[] Items)> _reviews = new();
        private bool _syncingSelection;

        private void ShowTextPage(object? sender, EventArgs e) => SwitchPage(false);
        private void ShowAnalysisPage(object? sender, EventArgs e) => SwitchPage(true);

        private void SwitchPage(bool analysis)
        {
            analysisPage.Visible = analysis;
            textPage.Visible = !analysis;
            var accent = Color.FromArgb(207, 85, 0);
            var neutral = Color.FromArgb(236, 238, 242);
            textTab.FlatAppearance.MouseOverBackColor = analysis ? Color.FromArgb(220, 226, 235) : Color.FromArgb(176, 65, 0);
            analysisTab.FlatAppearance.MouseOverBackColor = analysis ? Color.FromArgb(176, 65, 0) : Color.FromArgb(220, 226, 235);
            textTab.BackColor = analysis ? neutral : accent;
            analysisTab.BackColor = analysis ? accent : neutral;
            textTab.ForeColor = analysis ? WorkspaceTheme.Text : Color.White;
            analysisTab.ForeColor = analysis ? Color.White : WorkspaceTheme.Text;
            if (analysis) SyncReview();
        }

        private void PaintStatus(object? sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int diameter = 12 * actionsPanel.DeviceDpi / 96;
            int left = divider.Left + 2;
            foreach (var label in new[] { recognitionStatus, _qwenStatus }) {
                var color = label.Text.Contains("ошибка", StringComparison.OrdinalIgnoreCase)
                    ? Color.Salmon : label == _qwenStatus && !_qwenReady || label == recognitionStatus && IsRunning
                    ? Color.FromArgb(255, 153, 62) : Color.FromArgb(130, 239, 192);
                using var dot = new SolidBrush(color);
                e.Graphics.FillEllipse(dot, left, label.Top + (label.Height - diameter) / 2, diameter, diameter);
            }
        }

        private void ResizeQueue()
        {
            int height = 34 * listViewFiles.DeviceDpi / 96 * (_files.Count + 1);
            listViewFiles.Visible = _files.Count > 0;
            listViewFiles.Height = Math.Max(1, Math.Min(height, queuePanel.ClientSize.Height - listViewFiles.Top - 12));
            WorkspaceTheme.FitQueue(listViewFiles);
        }

        private void HistoryChanged(object? sender, EventArgs e)
        {
            if (history.SelectedIndex < 0) return;
            var view = _reviews[history.SelectedIndex].View;
            foreach (var entry in _reviews) entry.View.Visible = entry.View == view;
            view.BringToFront();
            if (SelectedFile is { } item)
                view.SelectCall(Array.IndexOf(_reviews[history.SelectedIndex].Items, item));
        }

        private void SyncReview()
        {
            if (_syncingSelection || SelectedFile is not { } item || history.SelectedIndex < 0) return;
            int index = history.SelectedIndex;
            if (!Array.Exists(_reviews[index].Items, file => file == item))
                index = _reviews.FindLastIndex(entry => entry.Items.Contains(item));
            if (index < 0) {
                if (analysisPage.Visible) SwitchPage(false);
                return;
            }
            history.SelectedIndex = index;
            _reviews[index].View.SelectCall(Array.IndexOf(_reviews[index].Items, item));
        }

        private void SelectAudio(AudioFileItem item)
        {
            if (!_rows.TryGetValue(item, out var row)) return;
            _syncingSelection = true;
            try {
                listViewFiles.SelectedItems.Clear();
                row.Selected = true;
                row.EnsureVisible();
            }
            finally { _syncingSelection = false; }
        }

        public MainForm(){
            InitializeComponent();
            WorkspaceTheme.StyleQueue(listViewFiles);
            actionsPanel.Paint += PaintStatus;
            _qwenStatus.TextChanged += (_, _) => actionsPanel.Invalidate();
            recognitionStatus.TextChanged += (_, _) => actionsPanel.Invalidate();
            queuePanel.Resize += (_, _) => ResizeQueue();
            listViewFiles.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            var rowImages = new ImageList { ImageSize = new Size(1, 32 * listViewFiles.DeviceDpi / 96) };
            listViewFiles.SmallImageList = rowImages;
            Disposed += (_, _) => rowImages.Dispose();
            ResizeQueue();
            WorkspaceTheme.StylePicker(history);
            WorkspaceTheme.StylePicker(_comboModel);
            SwitchPage(false);

            foreach (Control target in new Control[] { dropZone, queuePanel, queueTitle }) {
                target.AllowDrop = true;
                target.DragEnter += ListViewFiles_DragEnter;
                target.DragDrop += ListViewFiles_DragDrop;
            }
            btnAddFile.Enabled = true;
            btnAddFile.Click += BtnAddFile_Click;
            btnRemove.Click += BtnRemove_Click;
            btnRun.Click += BtnRun_Click;
            FormClosing += MainForm_FormClosing;

            var repoRoot = PythonTranscriber.FindRepoRoot();
            _transcriber = repoRoot != null ? new PythonTranscriber(repoRoot) : null;

            listViewFiles.AllowDrop = true;
            listViewFiles.ShowItemToolTips = true;
            listViewFiles.DragEnter += ListViewFiles_DragEnter;
            listViewFiles.DragDrop += ListViewFiles_DragDrop;
            listViewFiles.SelectedIndexChanged += (_, _) => {
                UpdateButtons();
                ShowSelectedTranscript();
                SyncReview();
            };
            listViewFiles.KeyDown += ListViewFiles_KeyDown;

            Shown += MainForm_Shown;

            InitModelSelector();

            Shown += StartQwenOnShown;
            FormClosed += (_, _) =>
            {
                _qwenLifetime.Cancel();
                _qwenServer?.Dispose();
                _qwenLifetime.Dispose();
            };

            UpdateButtons();
        }

        private void LogAnalysis(string message){
            if (IsDisposed || Disposing) return;
            _lastLogUtc = DateTime.UtcNow;
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            _logHistory.Enqueue(line);
            if (_logHistory.Count > 1000){
                _logHistory.Dequeue();
                if (_logText != null) _logText.Lines = _logHistory.ToArray();
            }
            else
                _logText?.AppendText(line + Environment.NewLine);
            if (_logText != null){
                _logText.SelectionStart = _logText.TextLength;
                _logText.ScrollToCaret();
            }
        }

        private void ShowAnalysisLog(){
            if (_logWindow != null) { _logWindow.Activate(); return; }
            _logWindow = new Form { Text = "Журнал Qwen", Width = 800, Height = 420 };
            _logText = new TextBox { BackColor = WorkspaceTheme.Surface, ForeColor = WorkspaceTheme.Text, Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, Text = string.Join(Environment.NewLine, _logHistory) + Environment.NewLine };
            _logWindow.Controls.Add(_logText);
            _logWindow.FormClosed += (_, _) => { _logWindow = null; _logText = null; };
            _logWindow.Show(this);
        }

        private const string UnpackedArchiveMessage =
            "Не найдены компоненты распознавания (папка transcriber).\n\n" +
            "Распакуйте архив целиком (правый клик → «Извлечь все») " +
            "и запустите программу из распакованной папки.";

        private void InitModelSelector(){
            _comboModel.Items.AddRange(new object[] { "Qwen2.5-3B", "Qwen2.5-14B" });
            _comboModel.SelectedItem = "Qwen2.5-14B";
            _comboModel.SelectedIndexChanged += StartQwenOnShown;
        }


        private void MainForm_Shown(object? sender, EventArgs e){
            var setupError = _transcriber is null ? UnpackedArchiveMessage : _transcriber.CheckSetup();
            if (setupError != null)
                MessageBox.Show(this, setupError, "Распознавание недоступно", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private async void StartQwenOnShown(object? sender, EventArgs e) {
            Shown -= StartQwenOnShown;
            string? root = PythonTranscriber.FindRepoRoot();
            if (root is null) {
                _qwenStatus.Text = "Qwen: папка приложения не найдена";
                return;
            }
            _qwenStatus.Text = "Qwen: загрузка модели...";
            var token = _qwenLifetime.Token;
            _loadingQwen = true;
            _qwenReady = false;
            UpdateButtons();
            _qwenServer?.Dispose();
            _qwenServer = new QwenServer(root, _comboModel.SelectedIndex == 1);
            _qwenServer.Diagnostic += LogAnalysis;
            LogAnalysis($"Загрузка {_comboModel.SelectedItem}");

            try {
                await _qwenServer.StartAsync(token);
                if (!token.IsCancellationRequested) {
                    _qwenReady = true;
                    LogAnalysis("Сервер готов, модель загружена.");
                    _qwenStatus.Text = "Qwen: готова";
                    UpdateButtons();   
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { 
                //Форма закрылась во время загрузки модели
            }
            catch (Exception ex) {
                _qwenStatus.Text = "Qwen: ошибка запуска";
                LogAnalysis(ex.Message);
                MessageBox.Show(this, ex.Message, "Запуск Qwen", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally {
                _loadingQwen = false;
                if (!IsDisposed && !token.IsCancellationRequested) {
                    UpdateButtons();
                    await StartPendingAnalysisAsync();
                }
            }
        }

        internal static async Task<string?> ExportToExcelAsync(string reportText, string outputXlsxPath, string audioName, string originalName, CancellationToken token)
        {
            string? root = PythonTranscriber.FindRepoRoot();
            if (root is null || string.IsNullOrWhiteSpace(reportText))
                return null;

            string pythonExe = Path.Combine(root, "transcriber", ".venv-gigaam", "Scripts", "python.exe");
            string scriptPath = Path.Combine(root, "transcriber", "export_excel.py");

            string packaged = Path.Combine(root, "transcriber", "export_excel.exe");
            bool bundled = !File.Exists(scriptPath) && File.Exists(packaged);
            if (bundled) pythonExe = packaged;
            if (!File.Exists(pythonExe) || (!bundled && !File.Exists(scriptPath)))
                throw new FileNotFoundException("Не установлен модуль экспорта Excel.");

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (!bundled) psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(outputXlsxPath);
            psi.ArgumentList.Add(audioName);
            psi.ArgumentList.Add(originalName);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            await proc.StandardInput.WriteAsync(reportText.AsMemory(), token);
            proc.StandardInput.Close();

            string stdout = await proc.StandardOutput.ReadToEndAsync(token);
            string stderr = await proc.StandardError.ReadToEndAsync(token);
            await proc.WaitForExitAsync(token);

            if (proc.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? "Ошибка конвертации в Excel" : stderr.Trim());

            return stdout.Trim();
        }

        private void BtnStop_Click(object? sender, EventArgs e)
        {
            _pendingAnalysis.Clear();
            _cts?.Cancel();
            _analysisCts?.Cancel();
            LogAnalysis("Запрошена остановка оценки.");
            UpdateButtons();
        }

        private async Task StartPendingAnalysisAsync()
        {
            if (!_qwenReady || _analysisRunning || IsRunning || _closeAfterRun ||
                _qwenLifetime.IsCancellationRequested || _pendingAnalysis.Count == 0) return;
            var ready = _pendingAnalysis.Where(item => _files.Contains(item) &&
                item.Status == FileStatus.Done && !string.IsNullOrWhiteSpace(item.JsonPath)).Distinct().ToArray();
            _pendingAnalysis.Clear();
            await AnalyzeBatchAsync(ready);
        }

        private async Task AnalyzeBatchAsync(AudioFileItem[] batch)
        {
            var server = _qwenServer;
            if (!_qwenReady || _analysisRunning || IsRunning || server is null) return;
            if (batch.Length == 0) return;
            var root = PythonTranscriber.FindRepoRoot();
            if (root == null) return;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(_qwenLifetime.Token);
            var token = operation.Token;
            var review = new ReviewForm(batch.Select(item => (item.FileName, item.JsonPath!)).ToArray(),
                File.ReadAllText(Path.Combine(root, "analysis", "checklist.txt")), _qwenLifetime.Token);
            _analysisCts = operation;
            review.Dock = DockStyle.Fill;
            review.CallSelected += index => { if (index >= 0) SelectAudio(batch[index]); };
            _reviews.Add((review, batch));
            emptyAnalysis.Visible = false;
            history.Visible = reviewHost.Visible = true;
            reviewHost.Controls.Add(review);
            history.Items.Add($"Проверка звонков   ·   {_comboModel.SelectedItem}   ·   {DateTime.Now:HH:mm:ss}   ·   Файлов: {batch.Length}");
            if (SelectedFile is { } selected && !batch.Contains(selected)) SelectAudio(batch[0]);
            history.SelectedIndex = _reviews.Count - 1;
            SwitchPage(true);
            int current = 0;
            _analysisRunning = true;
            string stage = "подготовка запроса";
            var elapsed = Stopwatch.StartNew();
            using var timer = new System.Windows.Forms.Timer { Interval = 1000 };

            void RefreshStatus()
            {
                if (!token.IsCancellationRequested)
                {
                    _qwenStatus.Text = $"Qwen: {current}/{batch.Length} · {stage} · {elapsed.Elapsed:hh\\:mm\\:ss}";
                    if (_logWindow != null)
                        _logWindow.Text = $"Журнал Qwen — после последнего события {(int)(DateTime.UtcNow - _lastLogUtc).TotalSeconds} с";
                }
            }

            void OnStageChanged(string value)
            {
                stage = value;
                LogAnalysis(value);
                RefreshStatus();
            }

            server.AnalysisStageChanged += OnStageChanged;
            timer.Tick += (_, _) => RefreshStatus();
            _qwenProgress.Visible = true;
            RefreshStatus();
            timer.Start();
            UpdateButtons();
            try
            {
                foreach (var item in batch)
                {
                    token.ThrowIfCancellationRequested();
                    current++;
                    OnStageChanged($"анализ {item.FileName}");
                    try
                    {
                        int index = current - 1;
                        review.StartCall(index);
                        var (path, report) = await server.AnalyzeCallAsync(item.JsonPath!, token,
                            snapshot => review.UpdateCall(index, snapshot));
                        token.ThrowIfCancellationRequested();
                        review.FinishCall(index, report, Path.ChangeExtension(path, ".xlsx"));
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        LogAnalysis($"Ошибка оценки {item.FileName}: {ex.Message}");
                        review.FailCall(current - 1, ex.Message);
                    }
                }
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                if (!review.IsDisposed) review.StopPendingCalls();
            }
            finally
            {
                server.AnalysisStageChanged -= OnStageChanged;
                timer.Stop();
                _analysisRunning = false;
                _analysisCts = null;
                if (!IsDisposed && !_qwenLifetime.IsCancellationRequested)
                {
                    review.BatchFinished();
                    _qwenProgress.Visible = false;
                    _qwenStatus.Text = token.IsCancellationRequested ? "Qwen · Оценка остановлена" : "Qwen · Готова";
                    UpdateButtons();
                }
            }
        }


        private void BtnAddFile_Click(object? sender, EventArgs e){
            var mask = string.Join(";", SupportedExtensions.Select(x => "*" + x));
            using var dialog = new OpenFileDialog{
                Title = "Выберите записи звонков",
                Filter = $"Аудио и видео ({string.Join(", ", SupportedExtensions)})|{mask}|Все файлы (*.*)|*.*",
                Multiselect = true
            };

            if (dialog.ShowDialog(this) == DialogResult.OK)
                AddFiles(dialog.FileNames, checkExtension: false);
        }

        private void ListViewFiles_DragEnter(object? sender, DragEventArgs e){
            e.Effect = !IsRunning && e.Data?.GetDataPresent(DataFormats.FileDrop) == true
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        private void ListViewFiles_DragDrop(object? sender, DragEventArgs e){
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                BeginInvoke(() => AddFiles(paths, checkExtension: true));
        }
        private void AddFiles(IEnumerable<string> paths, bool checkExtension){
            if (IsRunning)
                return;

            var skipped = new List<string>();

            listViewFiles.BeginUpdate();
            foreach (var path in paths){
                var name = Path.GetFileName(path);
                if (Directory.Exists(path)){
                    skipped.Add($"{name} — это папка");
                    continue;
                }
                if (!File.Exists(path)){
                    skipped.Add($"{name} — файл не найден");
                    continue;
                }
                if (checkExtension && !SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())){
                    skipped.Add($"{name} — формат не поддерживается");
                    continue;
                }
                if (_files.Any(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase))){
                    skipped.Add($"{name} — уже в списке");
                    continue;
                }

                var item = new AudioFileItem(path, new FileInfo(path).Length);
                if (item.SizeBytes == 0){
                    item.Status = FileStatus.Error;
                    item.Error = "пустой файл";
                }

                _files.Add(item);
                AddRow(item);
            }
            listViewFiles.EndUpdate();
            ResizeQueue();
            if (listViewFiles.SelectedItems.Count == 0 && listViewFiles.Items.Count > 0)
                listViewFiles.Items[0].Selected = true;
            UpdateButtons();

            if (skipped.Count > 0){
                MessageBox.Show(this,
                    "Не добавлены:\n\n" + string.Join("\n", skipped),
                    "Добавление файлов",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            return;
        }
        private void BtnRemove_Click(object? sender, EventArgs e) => RemoveSelected();

        private void ListViewFiles_KeyDown(object? sender, KeyEventArgs e){
            if (e.KeyCode == Keys.Delete && !IsRunning)
                RemoveSelected();
        }

        private void RemoveSelected(){
            if (IsRunning || _analysisRunning || listViewFiles.SelectedItems.Count == 0)
                return;

            listViewFiles.BeginUpdate();
            foreach (var row in listViewFiles.SelectedItems.Cast<ListViewItem>().ToList()){
                var item = (AudioFileItem)row.Tag!;
                _files.Remove(item);
                _rows.Remove(item);
                listViewFiles.Items.Remove(row);
            }
            listViewFiles.EndUpdate();
            ResizeQueue();
            if (listViewFiles.SelectedItems.Count == 0 && listViewFiles.Items.Count > 0)
                listViewFiles.Items[0].Selected = true;
            UpdateButtons();
            ShowSelectedTranscript();
        }

        private async void BtnRun_Click(object? sender, EventArgs e){
            if (IsRunning)
                return;

            if (_analysisRunning) return;
            if (!_files.Any(f => f.CanRunWith(SelectedModel))) {
                await AnalyzeBatchAsync(SelectedForAnalysis().ToArray());
                return;
            }

            var setupError = _transcriber is null
                ? UnpackedArchiveMessage
                : _transcriber.CheckSetup();
            if (setupError != null){
                MessageBox.Show(this, setupError, "Транскрибация недоступна", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var model = SelectedModel;
            var batch = _files.Where(f => f.CanRunWith(model)).ToList();
            if (batch.Count == 0)
                return;

            foreach (var item in batch){
                item.Status = FileStatus.Queued;
                item.Progress = 0;
                item.Error = null;
                RefreshRow(item);
            }

            var byPath = batch.ToDictionary(f => NormalizePath(f.FilePath), StringComparer.OrdinalIgnoreCase);

            SwitchPage(false);
            bool cancelled = false;
            _cts = new CancellationTokenSource();
            UpdateButtons();

            try{
                await _transcriber!.RunAsync(
                    batch.Select(f => f.FilePath).ToList(),
                    model,
                    ev => ApplyEvent(ev, byPath, batch, model),
                    _cts.Token);
            }
            catch (OperationCanceledException){
                cancelled = true;
            }
            catch (Exception ex){
                MessageBox.Show(this, ex.Message, "Ошибка транскрибации", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally{
                cancelled |= _cts.IsCancellationRequested;
                var reason = _cts.IsCancellationRequested ? "обработка прервана" : "обработка не завершена";
                foreach (var item in batch.Where(f => f.Status is FileStatus.Queued or FileStatus.Processing)){
                    item.Status = FileStatus.Error;
                    item.Error = reason;
                    RefreshRow(item);
                }

                _cts.Dispose();
                _cts = null;
                UpdateButtons();

                if (_closeAfterRun)
                    BeginInvoke(Close);
            }
            if (cancelled || _closeAfterRun || IsDisposed) return;
            _pendingAnalysis.AddRange(batch.Where(item => item.Status == FileStatus.Done &&
                !string.IsNullOrWhiteSpace(item.JsonPath)));
            if (!_qwenReady && _pendingAnalysis.Count > 0)
                LogAnalysis("Транскрипты готовы. Автоматический анализ ожидает запуска Qwen.");
            UpdateButtons();
            await StartPendingAnalysisAsync();
        }

        private void ApplyEvent(TranscriptionEvent ev, Dictionary<string, AudioFileItem> byPath, List<AudioFileItem> batch, string model){
            if (ev.Event == "model_error"){
                foreach (var queued in batch.Where(f => f.Status is FileStatus.Queued or FileStatus.Processing)){
                    queued.Status = FileStatus.Error;
                    queued.Error = "модель не загрузилась: " + ev.Error;
                    RefreshRow(queued);
                }
                return;
            }

            if (ev.File is null || !byPath.TryGetValue(NormalizePath(ev.File), out var item))
                return;

            switch (ev.Event){
                case "file_started":
                    item.Status = FileStatus.Processing;
                    item.Progress = 0;
                    break;

                case "progress":
                    item.Progress = Math.Clamp(ev.Percent, 0, 100);
                    break;

                case "file_done":
                    item.Status = FileStatus.Done;
                    item.Progress = 100;
                    item.Duration = TimeSpan.FromSeconds(ev.Duration);
                    item.ProcessingSeconds = ev.Processing;
                    item.Model = model;
                    item.TxtPath = ev.Txt;
                    item.JsonPath = ev.Json;
                    break;

                case "file_error":
                    item.Status = FileStatus.Error;
                    item.Error = ev.Error;
                    break;

                default:
                    return;
            }

            RefreshRow(item);
        }

        private void MainForm_FormClosing(object? sender, FormClosingEventArgs e){
            if (_reviews.Any(entry => entry.View.IsExporting)) {
                e.Cancel = true;
                MessageBox.Show(this, "Идёт сохранение Excel. Дождитесь завершения экспорта.");
                return;
            }
            if (!_closeAfterRun && (_analysisRunning || _reviews.Any(entry => entry.View.HasUnsaved)) &&
                MessageBox.Show(this, "Есть активный анализ или несохранённые оценки. Закрыть приложение?",
                    "Анализ звонков", MessageBoxButtons.YesNo) != DialogResult.Yes) {
                e.Cancel = true;
                return;
            }
            if (!IsRunning) return;
            e.Cancel = true;
            var answer = MessageBox.Show(this,
                "Идёт транскрибация. Прервать и выйти?\nУже готовые транскрипты сохранятся.",
                "Транскрибация не завершена",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (answer == DialogResult.Yes){
                _closeAfterRun = true;
                _cts!.Cancel();
            }
        }

        private static string NormalizePath(string path){
            try{
                return Path.GetFullPath(path);
            }
            catch (Exception){
                return path;
            }
        }

        private void AddRow(AudioFileItem item){
            var row = new ListViewItem(new[] { "", "", "", "" }) { Tag = item };
            _rows[item] = row;
            listViewFiles.Items.Add(row);
            RefreshRow(item);
        }
        private void RefreshRow(AudioFileItem item){
            if (!_rows.TryGetValue(item, out var row))
                return;

            row.SubItems[0].Text = item.FileName;
            row.SubItems[1].Text = FormatSize(item.SizeBytes);
            row.SubItems[2].Text = item.Duration is { } d ? d.ToString(@"mm\:ss") : "—";
            row.SubItems[3].Text = item.StatusText;
            row.ToolTipText = item.FilePath;
            row.ForeColor = item.Status switch {
                FileStatus.Error => Color.FromArgb(171, 43, 38),
                FileStatus.Done => Color.FromArgb(9, 116, 79),
                FileStatus.Processing => Color.FromArgb(172, 65, 0),
                _ => WorkspaceTheme.Text
            };
            if (item.Status == FileStatus.Processing)
                recognitionStatus.Text = $"GigaAM · {item.Progress}% · {item.FileName}";

            if (ReferenceEquals(item, SelectedFile))
                ShowSelectedTranscript();
        }

        private IEnumerable<AudioFileItem> SelectedForAnalysis() =>
            listViewFiles.SelectedItems.Cast<ListViewItem>().Select(row => row.Tag).OfType<AudioFileItem>()
                .Where(item => item.Status == FileStatus.Done && !string.IsNullOrEmpty(item.JsonPath));

        private void BtnAnalysisLog_Click(object? sender, EventArgs e) => ShowAnalysisLog();

        private AudioFileItem? SelectedFile =>
            listViewFiles.SelectedItems.Count == 1 ? (AudioFileItem)listViewFiles.SelectedItems[0].Tag! : null;

        private void ShowSelectedTranscript(){
            var item = SelectedFile;
            richTextTranscript.Clear();

            if (item is null){
                transcriptInfo.Text = "Выберите звонок из списка";
                return;
            }

            transcriptInfo.Text = item.FileName;

            switch (item.Status){
                case FileStatus.Done:
                    var title = item.FileName;
                    if (item.Model != null)
                        title += " · " + item.Model;
                    if (item.Duration is { } duration)
                        title += " · " + FormatDuration(duration);
                    if (item.ProcessingSeconds is { } seconds)
                        title += $" · распознано за {seconds:F0} с";
                    transcriptInfo.Text = title;
                    ShowTranscriptFile(item.TxtPath);
                    break;

                case FileStatus.Error:
                    AppendColored("Ошибка: " + item.Error, Color.FromArgb(171, 43, 38));
                    break;

                case FileStatus.Processing:
                    AppendColored(item.Progress > 0 ? $"Идёт распознавание… {item.Progress}%" : "Идёт распознавание GigaAM…", Color.FromArgb(181, 69, 0));
                    break;

                default:
                    AppendColored("Файл ещё не распознан", Color.FromArgb(181, 69, 0));
                    break;
            }
        }

        private void ShowTranscriptFile(string? txtPath){
            if (string.IsNullOrEmpty(txtPath) || !File.Exists(txtPath)){
                AppendColored("Файл транскрипта не найден: " + txtPath, Color.FromArgb(171, 43, 38));
                return;
            }

            string[] lines;
            try{
                lines = File.ReadAllLines(txtPath, System.Text.Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException){
                AppendColored("Не удалось прочитать транскрипт: " + ex.Message, Color.FromArgb(171, 43, 38));
                return;
            }

            richTextTranscript.SuspendLayout();
            using var bold = new Font(richTextTranscript.Font, FontStyle.Bold);
            foreach (var line in lines) {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var match = System.Text.RegularExpressions.Regex.Match(line,
                    @"^\[(?<time>[^\]]+)\]\s*(?:(?<id>SPEAKER_\d+|\?)\s*\((?<role>[^)]*)\):\s*)?(?<body>.*)$");
                if (!match.Success) {
                    AppendColored(line + "\n", WorkspaceTheme.Text);
                    continue;
                }
                string role = match.Groups["role"].Value;
                if (role == "не определено" || role == "не определена") role = match.Groups["id"].Value;
                if (role.Length > 0) role = char.ToUpperInvariant(role[0]) + role[1..];
                richTextTranscript.SelectionFont = bold;
                AppendColored(match.Groups["time"].Value.Replace("вЂ“", "–"), Color.FromArgb(201, 78, 0));
                if (role.Length > 0) AppendColored(" " + role + ":", WorkspaceTheme.Text);
                richTextTranscript.SelectionFont = richTextTranscript.Font;
                AppendColored(" " + match.Groups["body"].Value.Trim() + "\n", WorkspaceTheme.Text);
            }
            richTextTranscript.ResumeLayout();

            richTextTranscript.SelectionStart = 0;
            richTextTranscript.ScrollToCaret();
        }

        private void AppendColored(string text, Color color){
            richTextTranscript.SelectionStart = richTextTranscript.TextLength;
            richTextTranscript.SelectionLength = 0;
            richTextTranscript.SelectionColor = color;
            richTextTranscript.AppendText(text);
            richTextTranscript.SelectionColor = richTextTranscript.ForeColor;
        }

        private static string FormatDuration(TimeSpan d) =>
            d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss") : d.ToString(@"mm\:ss");

        private void UpdateButtons()
        {
            var running = IsRunning;
            queueTitle.Text = $"Звонки   ·   {_files.Count}";
            if (!running) recognitionStatus.Text = _files.Count == 0 ? "GigaAM · Ожидание файлов" :
                $"GigaAM · Распознано {_files.Count(f => f.Status == FileStatus.Done)} из {_files.Count}";
            else recognitionStatus.Text = "GigaAM · Подготовка аудио";
            dropZone.Enabled = btnAddFile.Enabled = !running;
            btnRemove.Enabled = !running && !_analysisRunning && listViewFiles.SelectedItems.Count > 0;
            btnRun.Enabled = !running && !_analysisRunning && (_files.Any(f => f.CanRunWith(SelectedModel))
                || (_qwenReady && SelectedForAnalysis().Any()));
            _comboModel.Enabled = !_loadingQwen && !_analysisRunning && !running && _comboModel.Items.Count > 0;
            listViewFiles.AllowDrop = !running;
            btnStop.Enabled = _cts is { IsCancellationRequested: false } ||
                _analysisCts is { IsCancellationRequested: false } || _pendingAnalysis.Count > 0;

            StyleActionButton(btnRun, btnRun.Enabled, Color.FromArgb(221, 88, 0));
            StyleActionButton(btnStop, btnStop.Enabled, Color.FromArgb(196, 56, 51));
        }

        private static void StyleActionButton(WorkspaceButton button, bool active, Color activeBack)
        {
            if (active)
            {
                button.BackColor = activeBack;
                button.ForeColor = Color.White;
                button.FlatAppearance.BorderSize = 0;
                button.Cursor = Cursors.Hand;
            }
            else
            {
                button.BackColor = Color.FromArgb(37, 43, 56);
                button.FlatAppearance.BorderSize = 1;
                button.FlatAppearance.BorderColor = Color.FromArgb(88, 99, 118);
                button.Cursor = Cursors.Default;
            }
            button.Invalidate();
        }

        private static string FormatSize(long bytes) => bytes switch{
            < 1024 => $"{bytes} Б",
            < 1024 * 1024 => $"{bytes / 1024.0:F0} КБ",
            _ => $"{bytes / 1024.0 / 1024.0:F1} МБ"
        };

        private void MainForm_Load(object sender, EventArgs e){

        }
    }
}


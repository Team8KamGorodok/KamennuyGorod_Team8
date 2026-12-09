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
        private readonly Queue<string> _logHistory = new();
        private Form? _logWindow;
        private TextBox? _logText;
        private DateTime _lastLogUtc;
        private CancellationTokenSource? _cts;
        private bool _closeAfterRun;

        private bool IsRunning => _cts != null;

        private string SelectedModel => PythonTranscriber.DefaultModel;

        public MainForm(){
            InitializeComponent();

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
            _logText = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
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
            _comboModel.SelectedIndex = 0;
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
                if (!IsDisposed && !token.IsCancellationRequested) UpdateButtons();
            }
        }

        private static async Task<string?> ExportToExcelAsync(string reportText, string outputXlsxPath, string audioName, CancellationToken token)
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

        private async void BtnAnalyze_Click(object? sender, EventArgs e)
        {
            var server = _qwenServer;
            if (!_qwenReady || _analysisRunning || IsRunning || server is null) return;
            var batch = SelectedForAnalysis().ToArray();
            if (batch.Length == 0) return;
            var results = new List<(string Name, string Path, string Text)>();
            int current = 0;
            var token = _qwenLifetime.Token;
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
                    current++;
                    OnStageChanged($"анализ {item.FileName}");
                    try
                    {
                        var (path, report) = await server.AnalyzeCallAsync(item.JsonPath!, token);
                        token.ThrowIfCancellationRequested();

                        // Determine where to save the .xlsx file (even if 'path' is empty)
                        string baseFile = !string.IsNullOrWhiteSpace(path) ? path : item.JsonPath!;
                        string targetXlsx = Path.ChangeExtension(baseFile, ".xlsx");
                        if (string.Equals(baseFile, item.JsonPath, StringComparison.OrdinalIgnoreCase))
                            targetXlsx = Path.Combine(
                                Path.GetDirectoryName(baseFile)!,
                                Path.GetFileNameWithoutExtension(baseFile) + "_analysis.xlsx");

                        string finalPath = path;
                        try
                        {
                            OnStageChanged($"экспорт в Excel {item.FileName}");
                            var excelPath = await ExportToExcelAsync(report, targetXlsx, item.FileName, token);
                            if (!string.IsNullOrEmpty(excelPath))
                            {
                                finalPath = excelPath;
                                LogAnalysis($"Отчёт (Excel): {excelPath}");
                            }
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            LogAnalysis($"Ошибка экспорта Excel для {item.FileName}: {ex.Message}");
                        }

                        results.Add((item.FileName, finalPath, report));
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        LogAnalysis($"Ошибка оценки {item.FileName}: {ex.Message}");
                        results.Add((item.FileName, "", $"Ошибка оценки: {ex.Message}"));
                    }
                }
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                server.AnalysisStageChanged -= OnStageChanged;
                timer.Stop();
                _analysisRunning = false;

                if (!token.IsCancellationRequested)
                {
                    _qwenProgress.Visible = false;
                    _qwenStatus.Text = "Qwen: готова";
                    UpdateButtons();
                }
            }
            var viewer = new Form
            {
                Text = "Результаты оценки звонков",
                Width = 1000,
                Height = 700,
                StartPosition = FormStartPosition.CenterParent
            };
            var tabs = new TabControl { Dock = DockStyle.Fill };
            foreach (var result in results)
            {
                var tab = new TabPage(result.Name);
                tab.Controls.Add(new RichTextBox
                {
                    Dock = DockStyle.Fill,
                    ReadOnly = true,
                    DetectUrls = false,
                    Text = result.Text
                });
                if (result.Path.Length > 0)
                    tab.Controls.Add(new TextBox { Dock = DockStyle.Bottom, ReadOnly = true, Text = result.Path });
                tabs.TabPages.Add(tab);
            }
            viewer.Controls.Add(tabs);
            viewer.Show(this);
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
            e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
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

            UpdateButtons();
            ShowSelectedTranscript();
        }

        private async void BtnRun_Click(object? sender, EventArgs e){
            if (IsRunning)
                return;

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

            }
            catch (Exception ex){
                MessageBox.Show(this, ex.Message, "Ошибка транскрибации", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally{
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
            if (!IsRunning)
                return;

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
            row.ForeColor = item.Status == FileStatus.Error ? Color.Firebrick : SystemColors.WindowText;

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
                lblTranscriptTitle.Text = "Транскрипт: файл не выбран";
                return;
            }

            lblTranscriptTitle.Text = item.FileName;

            switch (item.Status){
                case FileStatus.Done:
                    var title = item.FileName;
                    if (item.Model != null)
                        title += " · " + item.Model;
                    if (item.Duration is { } duration)
                        title += " · " + FormatDuration(duration);
                    if (item.ProcessingSeconds is { } seconds)
                        title += $" · распознано за {seconds:F0} с";
                    lblTranscriptTitle.Text = title;
                    ShowTranscriptFile(item.TxtPath);
                    break;

                case FileStatus.Error:
                    AppendColored("Ошибка: " + item.Error, Color.Firebrick);
                    break;

                case FileStatus.Processing:
                    AppendColored(item.Progress > 0 ? $"Идёт распознавание… {item.Progress}%" : "Идёт распознавание GigaAM…", SystemColors.GrayText);
                    break;

                default:
                    AppendColored("Файл ещё не распознан", SystemColors.GrayText);
                    break;
            }
        }

        private void ShowTranscriptFile(string? txtPath){
            if (string.IsNullOrEmpty(txtPath) || !File.Exists(txtPath)){
                AppendColored("Файл транскрипта не найден: " + txtPath, Color.Firebrick);
                return;
            }

            string[] lines;
            try{
                lines = File.ReadAllLines(txtPath, System.Text.Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException){
                AppendColored("Не удалось прочитать транскрипт: " + ex.Message, Color.Firebrick);
                return;
            }

            richTextTranscript.SuspendLayout();
            foreach (var line in lines){
                var close = line.StartsWith('[') ? line.IndexOf(']') : -1;
                if (close > 0){
                    AppendColored(line[..(close + 1)], SystemColors.GrayText);
                    AppendColored(line[(close + 1)..] + "\n", SystemColors.WindowText);
                }
                else{
                    AppendColored(line + "\n", SystemColors.WindowText);
                }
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

        private void UpdateButtons(){
            var running = IsRunning;
            btnAddFile.Enabled = !running;
            btnRemove.Enabled = !running && !_analysisRunning && listViewFiles.SelectedItems.Count > 0;
            btnRun.Enabled = !running && _comboModel.Items.Count > 0 && _files.Any(f => f.CanRunWith(SelectedModel));
            _comboModel.Enabled = !_loadingQwen && !_analysisRunning && !running && _comboModel.Items.Count > 0;
            listViewFiles.AllowDrop = !running;
            _btnAnalyze.Enabled = _qwenReady && !_analysisRunning && !running && SelectedForAnalysis().Any();
            if (_analysisRunning)
                btnRun.Enabled = false;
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


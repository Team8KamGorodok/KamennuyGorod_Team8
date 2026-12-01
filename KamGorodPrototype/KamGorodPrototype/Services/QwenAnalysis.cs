using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer {
    private const string CompactFormat = """
        Технический формат ответа имеет приоритет. Только запрошенные коды, строка на код:
        код|статус|балл|номера реплик через запятую либо -
        В = выполнено, Ч = частично выполнено, Н = не выполнено, П = неприменимо, Д = недостаточно данных.
        Балл только по шкале критерия, иначе -. Для В и Ч обязательны номера доказательств.
        Пример формата: A5.2|В|-|17
        Цитаты и время приложение добавит само. Для Ч, П, Д добавь пятое поле с короткой причиной.
        Для Н в пятом поле предложи конкретное действие. Для Д по A1 при отсутствии карточки и
        сведений в звонке пиши КАРТА. Для П по A3 при отсутствии возражения пиши БЕЗВОЗР.
        """;

    private static readonly Dictionary<string,string> Statuses = new(){
        ["В"]="Выполнено", ["Ч"]="Частично выполнено", ["Н"]="Не выполнено",
        ["П"]="Неприменимо", ["Д"]="Недостаточно данных"
    };

    // Локальный лексический поиск: редкие совпадения важнее частых слов.
    // Короткие основы позволяют сопоставлять часть русских словоформ.
    private static Segment[] Retrieve(Segment[] segments, string instruction, string[] codes){
        static HashSet<string> Terms(string text) =>
            Regex.Matches(text.ToLowerInvariant().Replace('ё', 'е'), @"[а-яa-z]{3,}|пп\b")
                .Select(m => m.Value[..Math.Min(5, m.Length)]).ToHashSet();

        var documents = segments.Select(s => Terms(s.Text)).ToArray();
        var frequency = documents.SelectMany(words => words).GroupBy(word => word)
            .ToDictionary(group => group.Key, group => group.Count());
        var selected = new SortedSet<int>();
        foreach (string code in codes){
            string? rule = instruction.Split('\n').FirstOrDefault(line => line.StartsWith(code + " —"));
            if (rule == null) continue;
            var weights = Terms(rule).Where(frequency.ContainsKey).ToDictionary(term => term,
                term => Math.Log((1.0 + segments.Length) / (1.0 + frequency[term])));
            var best = documents.Select((words, index) => new {
                Index = index, Score = words.Sum(word => weights.GetValueOrDefault(word)) / Math.Sqrt(Math.Max(1, words.Count))
            }).Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score).Take(3);
            foreach (var hit in best){
                for (int i = Math.Max(0, hit.Index - 2); i <= Math.Min(segments.Length - 1, hit.Index + 2); i++)
                    selected.Add(i);
            }
        }
        return selected.Select(index => segments[index]).ToArray();
    }

    private static readonly Dictionary<string, string> CandidatePatterns = new(){
        ["A1.2"] = @"\b(?:оборот\w*|выручк\w*)\b",
        ["A4.3"] = @"\b(?:безопасност\w*|охран\w*\s+труда|пожарн\w*|антитеррор\w*)\b",
        ["A5.2"] = @"\b(?:рино|сколков\w*)\b"
    };

    public async Task<(string Path, string Report)> AnalyzeCallAsync(string transcriptPath, CancellationToken token){
        _requests = 0;
        string checklist = await File.ReadAllTextAsync(Path.Combine(_projectRoot, "analysis", "checklist.txt"), token);
        var segments = await ReadSegmentsAsync(transcriptPath, token);
        var groups = ReadChecklistGroups(checklist);
        var criteria = Regex.Matches(checklist, @"(?m)^((?:A\d\.\d+|[BC]\d+)) — ([^.\r\n]+)")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        if (criteria.Count != 29) throw new InvalidDataException("Ожидалось 29 кодов в чек-листе.");
        string call = string.Join("\n", segments.Select(s => s.Input));
        var model = new FileInfo(Path.Combine(_projectRoot, "analysis", "models", ModelFileName));
        string signature = $"{typeof(QwenServer).Module.ModuleVersionId}|{model.Length}|{model.LastWriteTimeUtc.Ticks}|{checklist}|{call}|{string.Join(",", segments.Select(s => s.Time))}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))[..24];
        string path = Path.ChangeExtension(transcriptPath, $"analysis-{key}.md");
        if (File.Exists(path)){
            Diagnostic?.Invoke("Открыт сохранённый результат.");
            return (path, await File.ReadAllTextAsync(path, token));
        }
        var rows = new Dictionary<string,string>();
        var lookup = segments.ToDictionary(s => s.Id);
        rows["C3"] = $"C3 | {criteria["C3"]} | Недостаточно данных | — | Для оценки пауз требуется аудио.";
        async Task<bool> RequestRows(string instruction, string input, string[] codes, int budget, HashSet<int>? selected = null,
            Dictionary<string, HashSet<int>>? anchors = null){
            string prompt = instruction + "\n" + CompactFormat + "\nОцени только: " + string.Join(", ", codes);
            if (selected != null) prompt += "\nПеред тобой только подборка. Верни только полностью подтверждённые В. Если таких нет, ответь одним знаком -.";
            if (!await FitsAsync(prompt, input, budget, token)) return false;
            bool AcceptLine(string line){
                var f = line.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
                if (f.Length is < 4 or > 5 || !codes.Contains(f[0]) || !Statuses.TryGetValue(f[1], out var status)
                    || !Regex.IsMatch(f[2], @"^(?:[012]|—|-)$") || (selected != null && f[1] != "В")) return false;
                var ids = new List<int>();
                if (f[3] is not ("-" or "—")){
                    var parts = f[3].Split(',', StringSplitOptions.TrimEntries);
                    foreach (var part in parts){
                        if (int.TryParse(part, out int id) && lookup.ContainsKey(id) && (selected == null || selected.Contains(id)))
                            ids.Add(id);
                    }
                    if (ids.Count != parts.Length) return false;
                }
                if (f[1] is "В" or "Ч" && ids.Count == 0) return false;
                if (anchors != null && (!ids.Any(anchors[f[0]].Contains) ||
                    !(f[0] == "A1.2" ? f[2] == "2" : f[2] is "-" or "—"))) return false;
                string note = f.Length == 5 ? f[4] : "";
                if (f[1] != "В" && string.IsNullOrWhiteSpace(note)) return false;
                note = note switch {
                    "КАРТА" => "В звонке не уточнено. Карточка клиента недоступна.",
                    "БЕЗВОЗР" => "Клиент не озвучил возражения.",
                    _ => note
                };
                var quotes = ids.Distinct().Select(id => $"{lookup[id].Time} «{lookup[id].Text}»");
                string reason = string.Join(" ", quotes.Append(note)).Trim().Replace("|", "\\|");
                return rows.TryAdd(f[0], $"{f[0]} | {criteria[f[0]]} | {status} | {(f[2] == "-" ? "—" : f[2])} | {reason}");
            }
            int initialCount = rows.Count;
            await GenerateAsync(prompt, input, budget, token, acceptLine: line => {
                bool accepted = AcceptLine(line);
                if (accepted) AnalysisStageChanged?.Invoke($"получено оценок {rows.Count}/29");
                return accepted;
            }, allReceived: () => rows.Count - initialCount == codes.Length);
            return true;
        }
        async Task<bool> RequestGroup(string instruction, string input, string[] codes){
            if (!await RequestRows(instruction, input, codes, GroupAnswerTokens)) return false;
            var remaining = codes.Except(rows.Keys).ToArray();
            if (remaining.Length > 0){
                Diagnostic?.Invoke("Повтор пропущенных критериев: " + string.Join(", ", remaining));
                await RequestRows(instruction, input, remaining, GroupAnswerTokens);
            }
            return true;
        }

        async Task FindDirectEvidence(string instructionText, string[] codes){
            var anchors = new Dictionary<string, HashSet<int>>();
            var context = new SortedSet<int>();
            var selectedRules = new List<string>();
            var ruleLines = instructionText.Split('\n');
            foreach (var (code, pattern) in CandidatePatterns.Where(pair => codes.Contains(pair.Key))){
                var matches = new HashSet<int>();
                for (int i = 0; i < segments.Length && matches.Count < 4; i++){
                    if (!Regex.IsMatch(segments[i].Text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
                    matches.Add(segments[i].Id);
                    for (int j = Math.Max(0, i - 2); j <= Math.Min(segments.Length - 1, i + 2); j++)
                        context.Add(j);
                }
                if (matches.Count == 0) continue;
                anchors.Add(code, matches);
                selectedRules.Add(ruleLines.First(line => line.StartsWith(code + " —")) +
                    " Номера кандидатов: " + string.Join(", ", matches));
            }
            if (anchors.Count > 0){
                AnalysisStageChanged?.Invoke("поиск прямых подтверждений: " + string.Join(", ", anchors.Keys));
                var selection = context.Select(i => segments[i]).ToArray();
                string instruction = "Проверь действие менеджера по фрагментам. Карточка отсутствует. " +
                    "Учитывай роль говорящего и контекст. Для A4.3 простая презентация курса не подтверждает выяснение потребности. " +
                    "Для A5.2 одного упоминания названия недостаточно. Для каждого В сошлись на подходящего кандидата.\n" +
                    string.Join("\n", selectedRules);
                await RequestRows(instruction, string.Join("\n", selection.Select(s => s.Input)), anchors.Keys.ToArray(),
                    384, selection.Select(s => s.Id).ToHashSet(), anchors);
                Diagnostic?.Invoke($"Предварительно подтверждено: {anchors.Keys.Count(rows.ContainsKey)} из {anchors.Count}.");
            }
        }
        List<string>? evidence = null;
        foreach (var group in groups){
            var prefix = group.Title.Split('.')[0];
            var missing = criteria.Keys.Where(c => c.StartsWith(prefix, StringComparison.Ordinal) && !rows.ContainsKey(c)).ToArray();
            if (missing.Length == 0) continue;
            AnalysisStageChanged?.Invoke($"{group.Title} · готово {rows.Count}/29");
            if (await RequestGroup(group.Instruction, call, missing)) continue;
            await FindDirectEvidence(group.Instruction, missing);
            missing = missing.Except(rows.Keys).ToArray();
            if (missing.Length == 0) continue;
            var hits = Retrieve(segments, group.Instruction, missing);
            if (hits.Length > 0){
                AnalysisStageChanged?.Invoke($"Поиск: {group.Title}, отобрано реплик: {hits.Length}");
                await RequestRows(group.Instruction, string.Join("\n", hits.Select(s => s.Input)), missing,
                    GroupAnswerTokens, hits.Select(s => s.Id).ToHashSet());
            }
            missing = missing.Except(rows.Keys).ToArray();
            if (missing.Length == 0) continue;
            if (evidence == null){
                evidence = new();
                await CollectEvidenceAsync(segments, 0, segments.Length, evidence, token);
            }
            await RequestGroup(group.Instruction + "\nИсточник: наблюдения по всем частям звонка с исходными номерами.",
                string.Join("\n", evidence), missing);
        }
        bool complete = rows.Count == criteria.Count;
        var report = new StringBuilder();
        if (!complete) report.AppendLine($"Промежуточный отчёт: получено {rows.Count} из {criteria.Count} оценок.").AppendLine();
        report.AppendLine("Код | Критерий | Статус | Балл | Основание / действие").AppendLine("--- | --- | --- | --- | ---");
        foreach (string code in criteria.Keys)
            report.AppendLine(rows.GetValueOrDefault(code, $"{code} | {criteria[code]} | Оценка не получена | — | —"));
        if (!complete && evidence != null) report.AppendLine(string.Join("\n", evidence));
        if (!complete) path = Path.ChangeExtension(path, "partial.md");
        string result = report.ToString();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            await File.WriteAllTextAsync(temp, result, token);
            File.Move(temp, path, overwrite:true);
        }
        finally { File.Delete(temp); }
        return (path, result);
    }
}

using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer {
    private const string CompactFormat = """
        Верни только факты по схеме. Каждое поле факта — массив номеров исходных реплик, [] если подтверждения нет.
        opportunity: yes если ситуация возникла и была возможность действовать, no если нет ситуации или возможности,
        unknown если запись неоднозначна. context — номера реплик, показывающих возможность или препятствие.
        При пропуске укажи в context эпизод, где менеджер мог действовать. Не считай пропуском обрыв разговора.
        first и second проверяй отдельно. Для A3 возражением может быть спокойный отказ, ограничение или перенос решения без жалобы.
        Для A2.3 excluded только при явном ответе, что в ИРО не обучаются, тогда first и second пусты.
        Учитывай соседние реплики, включай все части разорванной фразы. Связывай факты только в одном контексте.
        Примеры ниже не являются доказательствами. Используй только номера из разговора. Баллы и текст не выводи.
        """;

    private static readonly Dictionary<string,string> Statuses = new(){
        ["В"]="Выполнено", ["Ч"]="Частично выполнено", ["Н"]="Не выполнено",
        ["П"]="Неприменимо", ["Д"]="Не удалось оценить"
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
                for (int i = Math.Max(0, hit.Index - 3); i <= Math.Min(segments.Length - 1, hit.Index + 3); i++)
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

    public async Task<(string Path, string Report)> AnalyzeCallAsync(string transcriptPath, CancellationToken token, Action<string>? progress = null){
        _requests = 0;
        string checklist = await File.ReadAllTextAsync(Path.Combine(_projectRoot, "analysis", "checklist.txt"), token);
        var segments = await ReadSegmentsAsync(transcriptPath, token);
        var groups = ReadChecklistGroups(checklist);
        var criteria = Regex.Matches(checklist, @"(?m)^((?:A\d\.\d+|[BC]\d+)) — ([^.\r\n]+)")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        if (criteria.Count != 29) throw new InvalidDataException("Ожидалось 29 кодов в чек-листе.");
        string call = string.Join("\n", segments.Select(s => s.Input));
        var model = new FileInfo(Path.Combine(_projectRoot, "analysis", "models", ModelFileName));
        // Increment when prompts, validation or report semantics change.
        const string analysisVersion = "7";
        var shards = model.Directory!.GetFiles(ModelFileName.Replace("00001-of-", "?????-of-"))
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .Select(file => $"{file.Name}:{file.Length}:{file.LastWriteTimeUtc.Ticks}");
        string signature = $"{analysisVersion}|{string.Join(",", shards)}|{checklist}|{call}|{string.Join(",", segments.Select(s => s.Time))}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))[..24];
        string path = Path.ChangeExtension(transcriptPath, $"analysis-{key}.md");
        if (File.Exists(path)){
            Diagnostic?.Invoke("Открыт сохранённый результат.");
            return (path, await File.ReadAllTextAsync(path, token));
        }
        var rows = new Dictionary<string,string>();
        var scores = new Dictionary<string,string>();
        var decisions = new Dictionary<string,string>();
        var lookup = segments.ToDictionary(s => s.Id);
        rows["C3"] = $"C3 | {criteria["C3"]} | Не удалось оценить | Для оценки пауз требуется аудио.";
        async Task<bool> RequestRows(string instruction, string input, string[] codes, int budget,
            HashSet<int>? selected = null, Dictionary<string, HashSet<int>>? anchors = null,
            bool summaryOnly = false){
            string prompt = instruction + "\n" + CompactFormat + "\nТолько " + string.Join(", ", codes);
            if (codes.Any(code => code.StartsWith("A3.")))
                prompt += """

                    Для A3 сначала найди конкретное препятствие клиента и последующий диалог по этой теме.
                    Сведения о бюджете сами по себе не возражение. Важно, мешает ли ограничение принять предложение.
                    first — реплики клиента с препятствием, second — только реакция менеджера на это препятствие.
                    Для одного эпизода повтори first во всех применимых пунктах. Не смешивай разные возражения.
                    Если менеджер мог отреагировать, но сменил тему, укажи yes, first, second=[] и в context его следующую реплику.
                    no допустимо при отсутствии препятствия или возможности действовать. При обрыве неясного эпизода — unknown.
                    A3.1: признание позиции. A3.2: вопрос о причине. A3.3: решение именно этой проблемы.
                    A3.4: конкретный следующий шаг по предложению менеджера. Не переноси одну реакцию на все четыре пункта.
                    """;
            if (selected != null || summaryOnly) prompt += "\nИсточник неполный. Если нет подтверждения, укажи unknown.";
            foreach (var code in codes){
                var rule = FactRules[code];
                prompt += $"\n{code}: first={rule.First}";
                if (rule.Second != null) prompt += $", second={rule.Second}";
                prompt += $". Пример: {rule.Example}";
            }
            if (!await FitsAsync(prompt, input, budget, token)) return false;
            var properties = codes.ToDictionary(code => code, FactSchema);
            var schema = new { type = "object", properties, required = properties.Keys.ToArray(), additionalProperties = false };
            string? answer = await GenerateAsync(prompt, input, budget, token, schema);
            if (answer == null) return true;
            JsonElement root;
            try { root = JsonSerializer.Deserialize<JsonElement>(answer); }
            catch (JsonException) {
                Diagnostic?.Invoke("Некорректный JSON: " + string.Join(", ", codes));
                return true;
            }
            if (root.ValueKind != JsonValueKind.Object) return true;
            foreach (string code in codes){
                if (!root.TryGetProperty(code, out var item) || item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("opportunity", out var opportunity)){
                    Diagnostic?.Invoke($"{code}: отсутствуют поля ответа");
                    continue;
                }
                var rule = FactRules[code];
                string status;
                var details = new List<string>();
                try {
                    var context = ReadIds(item, "context", lookup, selected);
                    var first = ReadIds(item, "first", lookup, selected);
                    var second = rule.Second == null ? Array.Empty<int>() : ReadIds(item, "second", lookup, selected);
                    var excluded = code == "A2.3" ? ReadIds(item, "excluded", lookup, selected) : Array.Empty<int>();
                    status = Decide(code, opportunity.ToString(), context, first, second, excluded, lookup, summaryOnly);
                    if (selected != null && status != "В") continue;
                    if (anchors != null && !first.Any(anchors[code].Contains)) continue;
                    void Cite(string label, int[] ids){
                        if (ids.Length == 0) return;
                        var quotes = ids.Select(id => $"{lookup[id].Time} «{lookup[id].Text.ReplaceLineEndings(" ")}»");
                        details.Add(label + " — " + string.Join(" ", quotes));
                    }
                    Cite("Контекст", context.Except(first).Except(second).Except(excluded).ToArray());
                    if (status != "Д"){
                        Cite(rule.First, first);
                        if (rule.Second != null) Cite(rule.Second, second);
                        Cite("Ответ об отсутствии обучения в ИРО", excluded);
                    }
                    if (status == "Ч" && rule.Second != null && code != "B3")
                        details.Add("Нет подтверждения для пункта «" + (first.Length == 0 ? rule.First : rule.Second) + "».");
                }
                catch (InvalidDataException ex){
                    Diagnostic?.Invoke($"{code}: {ex.Message}");
                    continue;
                }
                string note = (code, status) switch {
                    ("C2", "Ч") => "Для проверки дикции требуется аудио.",
                    ("C4", "Ч") => "Для проверки интонации требуется аудио.",
                    ("B3", "Ч") => "Актуальный повод не подтверждён.",
                    (_, "Н") => "В указанной ситуации действие не подтверждено.",
                    (_, "П") => "Ситуация или возможность выполнить действие отсутствовала.",
                    (_, "Д") when code.StartsWith("A1.") => "Недостаточно данных. Карточка недоступна.",
                    (_, "Д") => "Недостаточно данных для вывода.",
                    _ => ""
                };
                string score = (code, status) switch {
                    ("A1.3" or "A3.4", "В") => "1",
                    (_, "В") => "2",
                    (_, "Н") => "0",
                    ("A1.3" or "A3.4", "Ч") => "—",
                    (_, "Ч") => "1",
                    _ => "—"
                };
                scores.TryAdd(code, score);
                decisions[code] = status;
                string reason = string.Join(" ", details.Append(note)).Trim().Replace("|", "\\|");
                rows.TryAdd(code, $"{code} | {criteria[code]} | {Statuses[status]} | {reason}");
            }
            progress?.Invoke(string.Join("\n", rows.Values.Concat(scores.Select(pair => $"- {pair.Key} {criteria[pair.Key]} — {pair.Value}"))));
            AnalysisStageChanged?.Invoke($"получено оценок {rows.Count}/29");
            return true;
        }

        async Task<bool> RequestGroup(string instruction, string input, string[] codes, bool summaryOnly = false){
            for (int attempt = 0; attempt < 2; attempt++){
                if (!await RequestRows(instruction, input, codes, GroupAnswerTokens, summaryOnly: summaryOnly)) return false;
                codes = codes.Except(rows.Keys).ToArray();
                if (codes.Length == 0) return true;
                Diagnostic?.Invoke("Остались без оценки: " + string.Join(", ", codes));
            }
            foreach (string code in codes){
                Diagnostic?.Invoke($"Индивидуальная проверка {code}");
                await RequestRows(instruction, input, [code], 512, summaryOnly: summaryOnly);
            }
            // The full input fit. Do not summarize an entire call for invalid rows.
            foreach (string code in codes.Where(code => !rows.ContainsKey(code)))
                Diagnostic?.Invoke($"{code}: исчерпаны попытки, требуется проверка.");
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
                    for (int j = Math.Max(0, i - 3); j <= Math.Min(segments.Length - 1, i + 3); j++)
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
                    "Для A5.2 одного упоминания названия недостаточно. В first включи подходящего кандидата.\n" +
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
            if (prefix == "A3") {
                try {
                    var reactions = await AnalyzeObjectionsAsync(segments, missing, token);
                    foreach (var (code, reaction) in reactions) {
                        decisions[code] = reaction.Status;
                        scores[code] = reaction.Status switch {
                            "В" when code == "A3.4" => "1",
                            "В" => "2", "Ч" => "1", "Н" => "0", _ => "—"
                        };
                        rows[code] = $"{code} | {criteria[code]} | {Statuses[reaction.Status]} | {reaction.Evidence}";
                    }
                    progress?.Invoke(string.Join("\n", rows.Values.Concat(scores.Select(pair => $"- {pair.Key} {criteria[pair.Key]} — {pair.Value}"))));
                    missing = missing.Except(rows.Keys).ToArray();
                    if (missing.Length == 0) continue;
                }
                catch (Exception ex) when (!token.IsCancellationRequested) {
                    Diagnostic?.Invoke($"A3: повторная проверка по исходному разговору. {ex.Message}");
                }
                AnalysisStageChanged?.Invoke("A3 · 2/2 · проверка по всему разговору");
            }
            if (await RequestGroup(group.Instruction, call, missing)) continue;
            missing = missing.Except(rows.Keys).ToArray();
            await FindDirectEvidence(group.Instruction, missing);
            missing = missing.Except(rows.Keys).ToArray();
            if (missing.Length == 0) continue;
            var hits = Retrieve(segments, group.Instruction, missing);
            if (hits.Length > 0 && prefix != "A3"){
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
                string.Join("\n", evidence), missing, summaryOnly: true);
        }
        void MarkUncertain(string code, string reason){
            rows[code] = $"{code} | {criteria[code]} | Не удалось оценить | {reason}";
            scores.Remove(code);
            decisions[code] = "Д";
            Diagnostic?.Invoke($"{code}: {reason}");
        }
        if (decisions.GetValueOrDefault("A2.2") is "В" or "Ч" &&
            decisions.GetValueOrDefault("A2.1") is not ("В" or "Ч") &&
            decisions.GetValueOrDefault("A2.3") is not ("В" or "Ч"))
            MarkUncertain("A2.2", "Не удалось связать причины выбора и темы с конкретным поставщиком.");
        bool foundObjection = decisions.Any(entry => entry.Key.StartsWith("A3.") && entry.Value is "В" or "Ч" or "Н");
        if (foundObjection){
            foreach (var code in criteria.Keys.Where(key => key.StartsWith("A3.") && decisions.GetValueOrDefault(key) == "П"))
                MarkUncertain(code, "В других пунктах найдено возражение. Требуется проверить возможность реакции.");
        }
        var uncertain = decisions.Where(pair => pair.Value == "Д").Select(pair => pair.Key).ToArray();
        await RateUncertainAsync(uncertain, segments, checklist, rows, scores, token);
        foreach (string code in uncertain.Append("C3").Distinct()) {
            if (scores.GetValueOrDefault(code) is null or "—") {
                scores[code] = "0";
                rows[code] += " Подтверждённый контекст для оценки отсутствует.";
            }
            rows[code] += " Требует перепроверки.";
        }
        foreach (var (code, decision) in decisions) {
            if (decision != "П" || code is "C2" or "C3" or "C4") continue;
            scores[code] = code is "A1.3" or "A3.4" ? "1" : "2";
            rows[code] += " Максимальный балл по умолчанию за неприменимость. Требуется перепроверить применимость.";
        }
        bool complete = rows.Count == criteria.Count;
        var report = new StringBuilder();
        if (!complete) report.AppendLine($"Промежуточный отчёт: получено {rows.Count} из {criteria.Count} оценок.").AppendLine();
        report.AppendLine("Код | Критерий | Статус | Основание / действие").AppendLine("--- | --- | --- | ---");
        foreach (string code in criteria.Keys)
            report.AppendLine(rows.GetValueOrDefault(code, $"{code} | {criteria[code]} | Требуется проверка | Нет валидного ответа после повторных попыток."));
        report.AppendLine().AppendLine("### Баллы по отдельным критериям").AppendLine();
        foreach (string code in criteria.Keys)
            report.AppendLine($"- {code} {criteria[code]} — {scores.GetValueOrDefault(code, "без оценки").Replace("—", "без оценки")}");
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

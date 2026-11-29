using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer {
    private const string CompactFormat = """
        Выведи только строки по запрошенным кодам:
        код | статус (В/Ч/Н/П/Д) | балл или — | краткое основание.
        В = выполнено, Ч = частично выполнено, Н = не выполнено,
        П = неприменимо, Д = недостаточно данных.
        Для В и Ч укажи номер S и короткую цитату. Если нужны два подтверждения,
        укажи оба. Для Н кратко предложи конкретный вопрос или действие.
        Не повторяй названия критериев. Не добавляй заголовки.
        """;

    private static readonly Dictionary<string,string> Statuses = new(){
        ["В"]="Выполнено", ["Ч"]="Частично выполнено", ["Н"]="Не выполнено",
        ["П"]="Неприменимо", ["Д"]="Недостаточно данных"
    };

    public async Task<(string Path, string Report)> AnalyzeCallAsync(string transcriptPath, CancellationToken token){
        _requests = 0;
        string checklist = await File.ReadAllTextAsync(Path.Combine(_projectRoot, "analysis", "checklist.txt"), token);
        string[] segments = await ReadSegmentsAsync(transcriptPath, token);
        var groups = ReadChecklistGroups(checklist);
        var criteria = Regex.Matches(checklist, @"(?m)^((?:A\d\.\d+|[BC]\d+)) — ([^.\r\n]+)")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        if (criteria.Count != 29) throw new InvalidDataException("Ожидалось 29 кодов в чек-листе.");
        string call = string.Join("\n", segments);
        var model = new FileInfo(Path.Combine(_projectRoot, "analysis", "models", ModelFileName));
        string signature = $"{typeof(QwenServer).Module.ModuleVersionId}|{model.Length}|{model.LastWriteTimeUtc.Ticks}|{checklist}|{call}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))[..24];
        string path = Path.ChangeExtension(transcriptPath, $"analysis-{key}.md");
        if (File.Exists(path)){
            Diagnostic?.Invoke("Открыт сохранённый результат.");
            return (path, await File.ReadAllTextAsync(path, token));
        }
        var rows = new Dictionary<string,string>();
        var times = segments.ToDictionary(s => SegmentId(s).Trim('[',']'), s => s.Split(' ',3)[1]);
        async Task RequestRows(string instruction, string input, string[] codes, int budget){
            string prompt = instruction + "\n" + CompactFormat + "\nОцени только: " + string.Join(", ", codes);
            if (!await FitsAsync(prompt, input, budget, token)) return;
            string? reply = await GenerateAsync(prompt, input, budget, token, keepCompleteLines:true);
            foreach (string line in (reply ?? "").Split('\n')){
                string[] fields = line.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
                if (fields.Length != 4 || !codes.Contains(fields[0]) ||
                    !Statuses.TryGetValue(fields[1], out var status) || fields[3].Length == 0 ||
                    !Regex.IsMatch(fields[2], @"^(?:[012]|—|-)$")) continue;
                var references = Regex.Matches(fields[3], @"\bS\d+\b");
                if (references.Any(m => !times.ContainsKey(m.Value)) ||
                    ((fields[1] == "В" || fields[1] == "Ч") && references.Count == 0)) continue;
                string reason = Regex.Replace(fields[3], @"\bS\d+\b", m => times[m.Value]);
                rows.TryAdd(fields[0], $"{fields[0]} | {criteria[fields[0]]} | {status} | {fields[2]} | {reason}");
            }
        }
        string rules = checklist[..checklist.IndexOf("ФОРМАТ ОТВЕТА", StringComparison.Ordinal)];
        bool shortCall = segments.Length <= 6 && call.Length < 1200;
        AnalysisStageChanged?.Invoke(shortCall ? "компактная оценка короткого звонка" : "оценка звонка");
        await RequestRows(rules, call, criteria.Keys.ToArray(), shortCall ? 2048 : FullAnswerTokens);
        List<string>? evidence = null;
        foreach (var group in groups){
            var prefix = group.Title.Split('.')[0];
            var missing = criteria.Keys.Where(c => c.StartsWith(prefix, StringComparison.Ordinal) && !rows.ContainsKey(c)).ToArray();
            if (missing.Length == 0) continue;
            AnalysisStageChanged?.Invoke($"{group.Title} · готово {rows.Count}/29");
            string input = call;
            if (!await FitsAsync(group.Instruction + "\n" + CompactFormat + "\nОцени только: " + string.Join(", ", missing), input, GroupAnswerTokens, token)){
                if (evidence is null){
                    evidence = new();
                    await CollectEvidenceAsync(segments, 0, segments.Length, evidence, token);
                }
                input = string.Join("\n", evidence);
            }
            await RequestRows(group.Instruction, input, missing, GroupAnswerTokens);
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

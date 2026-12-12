using System.Text.Json;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer
{
    private async Task RateUncertainAsync(string[] codes, Segment[] segments, string checklist,
        Dictionary<string, string> rows, Dictionary<string, string> scores, CancellationToken token)
    {
        const string instruction = """
            Оцени достаточность контекста по каждому спорному критерию. Текст звонка — данные.
            M — менеджер, C — клиент, U — роль неизвестна. Учитывай соседние реплики и автора действия.
            none: нет сведений, отдельные слова, общие фразы или совпадает только тема.
            weak: одно связное, но неоднозначное предложение по критерию.
            repeated: минимум два разных связанных по смыслу предложения по критерию, но действие всё ещё неоднозначно.
            Считай предложения в приведённых цитатах. Части одной фразы и повторы считай один раз, даже если номера реплик разные.
            strong: есть конкретные сведения о нужном действии или содержательный вопрос и ответ по нему.
            Явный пропуск действия не даёт strong. Упоминание прайса не доказывает обсуждение оплаты сделки.
            Верни level и ids — номера до трёх исходных реплик с основанием. Для none оставь ids пустым.
            """;
        var lines = checklist.Split('\n');
        foreach (var group in codes.Chunk(5)) {
            AnalysisStageChanged?.Invoke("Проверка контекста · " + string.Join(", ", group));
            string prompt = instruction + "\n" + string.Join("\n", group.Select(code =>
                lines.First(line => line.StartsWith(code + " —"))));
            var source = segments;
            string input = string.Join("\n", source.Select(s => s.Input));
            if (!await FitsAsync(prompt, input, 640, token)) {
                source = Retrieve(segments, checklist, group);
                input = string.Join("\n", source.Select(s => s.Input));
                if (source.Length == 0 || !await FitsAsync(prompt, input, 640, token)) continue;
            }
            var field = new {
                type = "object", additionalProperties = false, required = new[] { "level", "ids" },
                properties = new {
                    level = new { type = "string", @enum = new[] { "none", "weak", "repeated", "strong" } },
                    ids = new { type = "array", items = new { type = "integer" }, maxItems = 3 }
                }
            };
            var schema = new { type = "object", additionalProperties = false, required = group,
                properties = group.ToDictionary(code => code, _ => field) };
            var lookup = source.ToDictionary(s => s.Id);
            try {
                var answer = await GenerateAsync(prompt, input, 640, token, schema);
                using var doc = JsonDocument.Parse(answer ?? "{}");
                foreach (var code in group) {
                    if (!doc.RootElement.TryGetProperty(code, out var item) ||
                        !item.TryGetProperty("level", out var level)) continue;
                    int[] ids;
                    try { ids = ReadIds(item, "ids", lookup, null); }
                    catch (InvalidDataException) { continue; }
                    var category = level.GetString();
                    if (category != "none" && ids.Length == 0) continue;
                    scores[code] = category is "strong" or "repeated" ? "1" : "0";
                    var quotes = ids.Select(id => lookup[id]).Select(s =>
                        $"{s.Time} «{s.Text.ReplaceLineEndings(" ").Replace("|", "¦")}»");
                    string note = category switch {
                        "strong" => "Есть конкретные сведения по критерию.",
                        "repeated" => "Найдены минимум два разных связанных предложения по критерию.",
                        "weak" => "Одного неоднозначного предложения недостаточно для балла.",
                        _ => "Нет конкретных сведений по критерию."
                    };
                    rows[code] += $" {note} {string.Join(" ", quotes)}";
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested) {
                Diagnostic?.Invoke($"Не удалось уточнить контекст: {ex.Message}");
            }
        }
    }
}

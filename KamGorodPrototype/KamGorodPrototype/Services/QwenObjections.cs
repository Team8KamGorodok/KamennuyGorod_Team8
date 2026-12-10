using System.Text.Json;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer
{
    private sealed record Reaction(string Status, string Evidence);

    private async Task<Dictionary<string, Reaction>> AnalyzeObjectionsAsync(
        Segment[] segments, string[] codes, CancellationToken token)
    {
        const string find = """
            Найди препятствия, которые клиент обозначил в ответ на предложение или при обсуждении обучения.
            Учитывай косвенные отказы, уже выбранного поставщика, отсутствие денег, времени, замены,
            перенос решения и условие «только бесплатно», если оно мешает предложению.
            Нейтральный рассказ о финансировании сам по себе не препятствие. Учитывай соседние реплики.
            M — менеджер, C — клиент, S — секретарь, U — роль определяется по смыслу.
            Верни ids: один номер ключевой реплики клиента на каждое отдельное возражение, без повторов.
            Если препятствий нет, верни пустой массив. Не оценивай действия менеджера.
            """;
        var detection = new {
            type = "object", additionalProperties = false, required = new[] { "ids" },
            properties = new { ids = new { type = "array", items = new { type = "integer" } } }
        };
        var anchors = new SortedSet<int>();
        async Task Scan(Segment[] part)
        {
            string input = string.Join("\n", part.Select(s => s.Input));
            if (!await FitsAsync(find, input, 384, token)) {
                if (part.Length <= 1) throw new InvalidDataException("Слишком длинная реплика A3");
                int mid = part.Length / 2;
                int overlap = Math.Min(4, mid / 2);
                await Scan(part[..(mid + overlap)]);
                await Scan(part[(mid - overlap)..]);
                return;
            }
            var answer = await GenerateAsync(find, input, 384, token, detection);
            using var json = JsonDocument.Parse(answer ?? "{}");
            if (!json.RootElement.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Не получены эпизоды A3");
            foreach (var id in ids.EnumerateArray()) {
                if (!id.TryGetInt32(out int number)) continue;
                var match = part.FirstOrDefault(s => s.Id == number);
                if (match != null && match.Speaker[0] is 'C' or 'U') anchors.Add(number);
            }
        }

        AnalysisStageChanged?.Invoke("A3 · 1/2 · поиск возражений клиента");
        await Scan(segments);
        var best = new Dictionary<string, Reaction>();
        if (anchors.Count == 0) return best;
        var action = new {
            type = "object", additionalProperties = false, required = new[] { "decision", "ids" },
            properties = new {
                decision = new { type = "string", @enum = new[] { "full", "partial", "missed", "unknown", "unavailable" } },
                ids = new { type = "array", items = new { type = "integer" }, maxItems = 3 }
            }
        };
        var schema = new { type = "object", additionalProperties = false, required = codes,
            properties = codes.ToDictionary(code => code, _ => action) };
        int episode = 0;
        foreach (int anchor in anchors) {
            AnalysisStageChanged?.Invoke($"A3 · 2/2 · реакция менеджера {++episode}/{anchors.Count}");
            int index = Array.FindIndex(segments, s => s.Id == anchor);
            var window = segments[Math.Max(0, index - 5)..Math.Min(segments.Length, index + 25)];
            string prompt = $"""
                Оцени реакцию на предполагаемое препятствие клиента в реплике {anchor}.
                M — менеджер, C — клиент, S — секретарь, U — определи по смыслу.
                Если препятствие не подтвердилось или роль неясна, ставь unknown.
                Проследи диалог до смены темы. Учитывай ответ через несколько реплик, в том числе разорванные фразы.
                A3.1 Признание позиции. «Поняла» непосредственно после ограничения может выражать понимание.
                A3.2 Уточнение причины, условий, сроков или исключений именно для этого ограничения.
                A3.3 Аргумент, который помогает преодолеть препятствие. Общая реклама не подходит.
                A3.4 Менеджер предлагает конкретный следующий шаг по этой проблеме. Инициатива клиента не засчитывается.
                Для каждого пункта full — действие выполнено, partial — выполнено частично. ids — номера реплик менеджера с действием.
                missed — менеджер явно пропустил действие, хотя мог выполнить. В ids приведи ответ менеджера,
                показывающий уход от вопроса или завершение темы. Пустой ответ и конец фрагмента не доказывают пропуск.
                unavailable — клиент прервал контакт и возможности не было. unknown — вывод неоднозначен.
                """;
            string input = string.Join("\n", window.Select(s => s.Input));
            if (!await FitsAsync(prompt, input, 640, token)) continue;
            var answer = await GenerateAsync(prompt, input, 640, token, schema);
            using var json = JsonDocument.Parse(answer ?? "{}");
            var lookup = window.ToDictionary(s => s.Id);
            foreach (string code in codes) {
                if (!json.RootElement.TryGetProperty(code, out var item) ||
                    !item.TryGetProperty("decision", out var decision)) continue;
                string status = decision.GetString() switch {
                    "full" => "В", "partial" when code != "A3.4" => "Ч", "missed" => "Н",
                    "unavailable" => "П", _ => "Д"
                };
                int[] ids;
                try { ids = ReadIds(item, "ids", lookup, null); }
                catch (InvalidDataException) { continue; }
                if (status is "В" or "Ч" or "Н" && (ids.Length == 0 ||
                    ids.Any(id => id <= anchor || lookup[id].Speaker[0] is 'C' or 'S'))) status = "Д";
                if (status == "Н" && !ids.Any(id => lookup[id].Speaker[0] == 'M')) status = "Д";
                if (best.TryGetValue(code, out var prior) && Rank(prior.Status) >= Rank(status)) continue;
                string Quote(Segment s) => $"{s.Time} «{s.Text.ReplaceLineEndings(" ").Replace("|", "¦")}»";
                string evidence = "Слова клиента — " + Quote(segments[index]);
                if (status is "В" or "Ч" or "Н")
                    evidence += " Ответ менеджера — " + string.Join(" ", ids.Select(id => Quote(lookup[id])));
                if (status == "Н") evidence += " Модель определила пропуск действия при наличии возможности.";
                best[code] = new Reaction(status, evidence);
            }
        }
        return best;

        static int Rank(string status) => status switch { "В" => 5, "Ч" => 4, "Д" => 3, "Н" => 2, _ => 1 };
    }
}

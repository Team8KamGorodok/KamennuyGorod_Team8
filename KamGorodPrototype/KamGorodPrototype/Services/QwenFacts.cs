using System.Text.Json;
using System.Text.RegularExpressions;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer
{
    // Смысловые примеры по методике продаж и справочнику RM. Только для инструкции.
    private sealed record FactRule(string First, string Example, string? Second = null);
    private static readonly Dictionary<string, FactRule> FactRules = new(){
        ["A1.1"] = new("Штат педагогов", "В штате около 50 — да. Отправим двоих на курс — нет."),
        ["A1.2"] = new("Годовой оборот", "Выручка за год — да. Бюджет обучения — нет."),
        ["A1.3"] = new("Общий порядок оплаты", "Платят сами педагоги — да. Цена курса ничего не говорит об источнике."),
        ["A2.1"] = new("Организация обучения", "Учимся в Томском институте — да. Этим пользовались — недостаточно."),
        ["A2.2"] = new("Причина выбора", "Выбираем ИРО из-за цены. Очно или заочно — вопрос о формате.", "Темы у того же поставщика"),
        ["A2.3"] = new("Обучаются в ИРО", "При явном отказе от обучения в ИРО укажи excluded. Квоты сами по себе не доказывают обучение.", "Платно или бесплатно в ИРО"),
        ["A2.4"] = new("Условие сотрудничества", "Готовы с вами работать по охране труда — да. Пришлите прайс — недостаточно.", "Направление для сотрудничества"),
        ["A3.1"] = new("Возражение", "Понимаю после отказа — признание. Простое приветствие не подходит.", "Признание позиции"),
        ["A3.2"] = new("Возражение", "Нет бюджета → Когда выделят средства? Вопрос о штате не подходит.", "Уточнение причины"),
        ["A3.3"] = new("Возражение", "Нет замены → Можно учиться после работы. Общая реклама не подходит.", "Аргумент против этой причины"),
        ["A3.4"] = new("Возражение", "Пока рано → Давайте созвонимся в мае. Вам понятно? не призыв.", "Предложенный шаг"),
        ["A4.1"] = new("Число к обучению", "Обучим троих по ОВЗ. Общий штат не указывает число к обучению.", "Актуальные программы"),
        ["A4.2"] = new("Потребность ЛПР", "Что нужно вам как директору? Соедините с директором — только выход на ЛПР."),
        ["A4.3"] = new("Потребность в безопасности", "Нужна охрана труда? ОВЗ и ИИ сами по себе не подходят."),
        ["A4.4"] = new("Потребность узких специалистов", "Логопедам нужно обучение? Слово педагоги слишком общее."),
        ["A4.5"] = new("Потребность в переподготовке", "Нужна ли переподготовка? Перечень курсов не является вопросом."),
        ["A5.1"] = new("Свойство предложения", "Дистанционно → без замены педагогов. Одного формата мало.", "Выгода клиенту"),
        ["A5.2"] = new("УТП", "Обучение через Сколково — да. Одно название недостаточно."),
        ["A5.3"] = new("Предложение сотрудничества", "Предлагаю договор со скидкой. Раньше работали — прошлое.", "Выгода партнёрства"),
        ["A6.1"] = new("Условие сделки", "Цена до пятницы → оформляем сегодня? Одна цена не закрывает сделку.", "Переход к решению"),
        ["A6.2"] = new("Оплата текущей сделки", "Вам удобна рассрочка по договору? Кто обычно платит — другой вопрос."),
        ["A6.3"] = new("Следующее действие", "Завтра пришлю договор. Дата появления бюджета сама по себе не срок действия.", "Срок этого действия"),
        ["B1"] = new("Слова клиента", "Нет денег → Когда будет бюджет? Изолированное угу недостаточно.", "Связанная реакция менеджера"),
        ["B2"] = new("Первое обращение", "Анна, уточню — обращение. Позовите Анну — нет.", "Второе обращение к тому же ЛПР"),
        ["B3"] = new("Актуальный повод", "Новый приказ как причина звонка — актуальный. Ранее общались — только общий.", "Прошлый контакт или общий повод"),
        ["C1"] = new("Приветствие менеджера", "Здравствуйте и до свидания от менеджера. Ответ секретаря не засчитывать.", "Прощание менеджера"),
        ["C2"] = new("Понятная речь", "Оцени содержательные фразы менеджера. Угу недостаточно."),
        ["C4"] = new("Вежливая формулировка", "Будьте добры — вежливость. Тон по тексту неизвестен.")
    };

    private static object FactSchema(string code){
        var ids = new { type = "array", items = new { type = "integer" }, maxItems = 3 };
        var fields = new Dictionary<string,object>{
            ["opportunity"] = new { type = "string", @enum = new[]{"yes","no","unknown"} },
            ["context"] = ids, ["first"] = ids
        };
        if (FactRules[code].Second != null) fields["second"] = ids;
        if (code == "A2.3") fields["excluded"] = ids;
        return new { type = "object", additionalProperties = false, required = fields.Keys.ToArray(), properties = fields };
    }

    private static int[] ReadIds(JsonElement item, string key, Dictionary<int,Segment> lookup, HashSet<int>? selected){
        if (!item.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 3)
            throw new InvalidDataException($"Неверное поле {key}");
        var ids = new SortedSet<int>();
        foreach (var number in array.EnumerateArray()){
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out int id) ||
                !lookup.ContainsKey(id) || selected != null && !selected.Contains(id))
                throw new InvalidDataException($"Недоступная реплика в {key}");
            ids.Add(id);
        }
        return ids.ToArray();
    }

    private static string Decide(string code, string opportunity, int[] context, int[] first, int[] second,
        int[] excluded, Dictionary<int,Segment> lookup, bool summary){
        bool a = first.Length > 0, b = second.Length > 0;
        bool pair = code.StartsWith("A3.") || code == "B1";
        bool manager(int id) => lookup[id].Speaker[0] is 'M' or 'U';
        string Text(int[] ids) => string.Join(" ", ids.Select(id => lookup[id].Text));
        if (code.StartsWith("A3.") && a && b &&
            !first.Any(client => !lookup[client].Speaker.StartsWith("M") &&
                second.Any(response => response > client && manager(response))))
            throw new InvalidDataException("Нет ответа менеджера после возражения клиента");
        if (opportunity == "unknown") return "Д";
        if (opportunity == "no"){
            if (b || excluded.Length > 0 || a && !pair) throw new InvalidDataException("Действие при отсутствии возможности");
            return summary ? "Д" : "П";
        }
        if (opportunity != "yes") throw new InvalidDataException("Неясная применимость");
        if (pair && (b && !a || a && first.All(id => lookup[id].Speaker.StartsWith("M")) ||
            b && !second.Any(id => manager(id) && id > first[0])))
            throw new InvalidDataException("Нужна связка клиента и последующего ответа менеджера");
        if (code.StartsWith("A3.") && !a) return "Д";
        if (code is "B2" or "C1" or "C2" or "C4" or "B3" || code.StartsWith("A5.") || code.StartsWith("A6.")){
            if (a && !first.Any(manager) || b && !second.Any(manager))
                throw new InvalidDataException("Отсутствует реплика менеджера");
        }
        if (a && CandidatePatterns.TryGetValue(code, out var pattern) && !Regex.IsMatch(Text(first), pattern, RegexOptions.IgnoreCase))
            throw new InvalidDataException("Не подтверждена тема");
        if (code == "A2.1" && a && !Regex.IsMatch(Text(first), @"\b(?:[А-ЯЁ]{2,}|[Ии]нститут\w*|[Цц]ентр\w*|[Уу]ниверситет\w*|[Аа]кадеми\w*|[А-ЯЁ]\w+овича)\b"))
            throw new InvalidDataException("Не найден поставщик");
        if (code == "A2.3"){
            if (excluded.Length > 0){
                if (a || b || !Regex.IsMatch(Text(excluded), @"\b(не|нет)\b", RegexOptions.IgnoreCase))
                    throw new InvalidDataException("Противоречие по ИРО");
                return "В";
            }
            if (b && !a) throw new InvalidDataException("Не установлено обучение в ИРО");
        }
        if (code == "B2" && a && b && !second.Any(id => id > first[0]))
            throw new InvalidDataException("Повтор одного обращения");
        if (code == "C1"){
            if (a && !Regex.IsMatch(Text(first), "здравств|доброе утро|добрый|привет", RegexOptions.IgnoreCase) ||
                b && !Regex.IsMatch(Text(second), "до свидания|до встречи|до связи|всего доброго|хорошего|прощайте", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Не подтверждено приветствие или прощание");
        }
        if (code == "B3" && a && Regex.IsMatch(Text(first), "общались|созванивались|договаривались", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(Text(first), "приказ|изменени|новы|вступил|требован", RegexOptions.IgnoreCase)) return "Ч";
        if (pair && b) return "В";
        if (!pair && (a || b)){
            if (code == "B3") return a ? "В" : "Ч";
            if (code is "C2" or "C4") return "Ч";
            return a && (FactRules[code].Second == null || b) ? "В" : "Ч";
        }
        if (code.StartsWith("A3.") && !context.Any(id => id > first.Max() && lookup[id].Speaker[0] == 'M'))
            return "Д";
        if (summary || code.StartsWith("A1.") || context.Length == 0) return "Д";
        return "Н";
    }
}

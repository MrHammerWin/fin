using System.Globalization;

namespace FinPlan;

public sealed class GenerationPeriod
{
    private GenerationPeriod(DateOnly start, DateOnly end)
    {
        Start = start;
        End = end;
    }

    public DateOnly Start { get; }
    public DateOnly End { get; }

    public static GenerationPeriod? Parse(string? start, string? end)
    {
        if (start is null && end is null) return null;
        if (!DateOnly.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) ||
            !DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last))
            throw new ArgumentException("Укажите даты начала и конца периода в формате ГГГГ-ММ-ДД.");
        if (last <= first) throw new ArgumentException("Дата конца периода должна быть позже даты начала.");
        if (first.Year <= 9996 && last > first.AddYears(3))
            throw new ArgumentException("Максимальный период генерации — три года.");
        return new GenerationPeriod(first, last);
    }
}

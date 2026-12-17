namespace LogisticsTenderDemo.Core;

internal static class Guard
{
    public static string Text(string? value, string field, int maxLength)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0)
            throw new RuleViolationException($"{field} is required.");
        if (text.Length > maxLength)
            throw new RuleViolationException($"{field} can have at most {maxLength} characters.");
        return text;
    }
}

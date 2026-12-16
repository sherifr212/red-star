namespace RedStar.Forge.Tools;

/// <summary>Truncates tool output to a budget, keeping the head and the tail (errors usually live at the end).</summary>
internal static class OutputLimiter
{
    public static string Limit(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars)
        {
            return text;
        }

        var head = maxChars * 2 / 3;
        var tail = maxChars - head;
        var omitted = text.Length - head - tail;
        return string.Concat(text.AsSpan(0, head), $"\n… [{omitted} characters omitted] …\n", text.AsSpan(text.Length - tail));
    }

    public static string Shorten(string text, int max)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
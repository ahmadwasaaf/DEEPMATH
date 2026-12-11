namespace BatchStudio.App.Services;

/// <summary>0.51.0: a text reads right to left when its first letter is Arabic (an English text stays left to right).</summary>
public static class TextDirection
{
    public static System.Windows.FlowDirection Of(string? text)
    {
        foreach (var c in text ?? "")
            if (char.IsLetter(c))
                return c is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\uFB50' and <= '\uFEFF'
                    ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight;
        return System.Windows.FlowDirection.LeftToRight;
    }
}

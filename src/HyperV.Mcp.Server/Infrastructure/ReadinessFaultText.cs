using System.Text;

namespace HyperV.Mcp.Server.Infrastructure;

/// <summary>Builds the bounded, redacted fault text for an unexpected readiness exception (WR-D33).</summary>
public static class ReadinessFaultText
{
    private const int OuterLimit = 150;
    private const int TotalLimit = 300;

    public static string Describe(Exception fault, string secret)
    {
        ArgumentNullException.ThrowIfNull(fault);
        ArgumentNullException.ThrowIfNull(secret);

        // Redact before cutting at 150 characters to prevent password fragments.
        var text = Cut(Clean(DescribePart(fault), secret), OuterLimit);
        var innermost = fault;
        while (innermost.InnerException is not null)
            innermost = innermost.InnerException;
        if (!ReferenceEquals(innermost, fault))
            text += "; inner " + DescribePart(innermost);

        return Cut(Clean(text, secret).TrimEnd('.'), TotalLimit);
    }

    // Redact again: normalization can rejoin passwords split by control characters or whitespace.
    private static string Clean(string text, string secret) =>
        Redact(Normalize(Redact(text, secret)), secret);

    private static string DescribePart(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : $"{exception.GetType().Name}: {exception.Message}";

    private static string Redact(string text, string secret) =>
        StderrSpillHelper.RedactDefensively(CredentialResolver.RedactPasswordRepresentations(text, secret));

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (char.IsControl(character))
                continue;
            if (pendingSpace)
                builder.Append(' ');
            pendingSpace = false;
            builder.Append(character);
        }
        return builder.ToString();
    }

    private static string Cut(string text, int limit) =>
        text.Length <= limit ? text : text[..(limit - 1)] + "…";
}

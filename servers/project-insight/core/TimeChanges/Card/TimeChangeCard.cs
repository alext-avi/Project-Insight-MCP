using System.Security.Cryptography;
using System.Text;

namespace ProjectInsightMCP.TimeChanges;

/// <summary>The MCP Apps review card, embedded in Core so any host can serve it.</summary>
public static class TimeChangeCard
{
    private const string ResourceName = "ProjectInsightMCP.TimeChanges.Card.time-changes.html";

    private static readonly Lazy<string> Content = new(() =>
    {
        using var stream = typeof(TimeChangeCard).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static string Html => Content.Value;

    private static readonly Lazy<string> Hash = new(() =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Html)))[..12]);

    /// <summary>
    /// The first 12 hex digits of the card's SHA-256. It goes into the card's resource URI, because hosts keep a card
    /// they fetched under a URI: a changed card needs a new URI or clients keep showing the old one.
    /// </summary>
    public static string Version => Hash.Value;
}

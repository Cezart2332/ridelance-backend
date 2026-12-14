namespace Infrastructure.Ai;

public sealed class OpenRouterOptions
{
    public const string SectionName = "OpenRouter";

    public string? ApiKey { get; set; }

    /// <summary>
    /// Gemini 4 Hydrogen: citește nativ PDF-uri și poze (bonuri fotografiate, facturi, rapoarte Z).
    /// Se schimbă din configurare (<c>OPENROUTER_MODEL</c>), fără cod.
    /// </summary>
    public string Model { get; set; } = "google/gemini-4-hydrogen";

    /// <summary>
    /// Cât „gândește” modelul înainte să răspundă (<c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>);
    /// gol = implicitul modelului. Pentru generarea de text (descrierea firmei): un om așteaptă în
    /// fața butonului, deci rămâne scurt.
    /// </summary>
    public string? ReasoningEffort { get; set; } = "low";

    /// <summary>
    /// Același lucru, pentru citirea documentelor: <c>medium</c>. Pe <c>low</c> extragerea mergea, dar
    /// modelul nu se mai uita la ce face un act oficial — antet, ștampilă, MRZ, rubrica ITP — și
    /// trecea o adeverință scrisă în Word. A stat o vreme pe <c>high</c> cât părea că citește prost;
    /// cauza era promptul (interzicea CNP-ul, seria și numărul), nu gânditul. Se schimbă din
    /// configurare (<c>OpenRouter__DocumentReasoningEffort</c>), fără cod.
    /// </summary>
    public string? DocumentReasoningEffort { get; set; } = "medium";

    public string BaseUrl { get; set; } = "https://openrouter.ai/api/v1";

    /// <summary>Parametrul <c>reasoning</c> din cerere, sau <c>null</c> ca să nu se trimită deloc.</summary>
    public object? Reasoning => ReasoningFor(ReasoningEffort);

    /// <summary>Parametrul <c>reasoning</c> pentru citirea documentelor.</summary>
    public object? DocumentReasoning => ReasoningFor(DocumentReasoningEffort);

    private static object? ReasoningFor(string? effort) =>
        string.IsNullOrWhiteSpace(effort) ? null : new { effort };
}

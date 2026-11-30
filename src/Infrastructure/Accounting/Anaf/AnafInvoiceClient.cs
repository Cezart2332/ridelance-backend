using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Application.Abstractions.Anaf;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace Infrastructure.Accounting.Anaf;

/// <summary>
/// Serviciile e-Factura de trimitere: <c>upload</c> / <c>uploadb2c</c>, <c>stareMesaj</c> și
/// validarea publică. ANAF răspunde la primele două cu XML, cu 200 și la erori.
/// </summary>
internal sealed class AnafInvoiceClient(HttpClient http, ILogger<AnafInvoiceClient> logger) : IAnafInvoiceClient
{
    private const string ProductionBase = "https://api.anaf.ro/prod/FCTEL/rest";
    private const string TestBase = "https://api.anaf.ro/test/FCTEL/rest";
    private static readonly Uri Validator = new("https://webservicesp.anaf.ro/prod/FCTEL/rest/validare/FACT1");

    public async Task<AnafUpload> UploadAsync(string accessToken, string cif, string xml, bool consumer, bool testEnvironment, CancellationToken cancellationToken)
    {
        string url = $"{Base(testEnvironment)}/{(consumer ? "uploadb2c" : "upload")}?standard=UBL&cif={Uri.EscapeDataString(cif)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = XmlContent(xml) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return ParseUpload(body);
            }

            logger.LogWarning("Încărcarea în e-Factura: HTTP {Status}", (int)response.StatusCode);
            string error = $"ANAF a răspuns cu HTTP {(int)response.StatusCode}. {Cut(body)}".Trim();
            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => new(AnafUploadOutcome.NotSent, null, error),
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound => new(AnafUploadOutcome.Refused, null, error),
                _ => new(AnafUploadOutcome.Unknown, null, error),
            };
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Încărcarea în e-Factura a eșuat");
            // Fără conexiune, cererea n-a plecat; altfel a căzut pe drum și nu știm dacă a ajuns.
            bool neverSent = exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError;
            return new(neverSent ? AnafUploadOutcome.NotSent : AnafUploadOutcome.Unknown, null, "ANAF nu răspunde.");
        }
        catch (TaskCanceledException exception)
        {
            // Și o oprire a serverului la mijloc lasă cererea fără răspuns: poate a ajuns.
            logger.LogWarning(exception, "Încărcarea în e-Factura: fără răspuns");
            return new(AnafUploadOutcome.Unknown, null, "ANAF nu a răspuns la timp.");
        }
    }

    public async Task<Result<AnafUploadStatus>> StatusAsync(string accessToken, string uploadId, bool testEnvironment, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base(testEnvironment)}/stareMesaj?id_incarcare={Uri.EscapeDataString(uploadId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            return response.IsSuccessStatusCode ? ParseStatus(body) : Result.Failure<AnafUploadStatus>(AnafErrors.Http(response.StatusCode));
        }
        catch (Exception exception) when (IsTransport(exception, cancellationToken))
        {
            logger.LogWarning(exception, "Starea încărcării e-Factura nu s-a putut citi");
            return Result.Failure<AnafUploadStatus>(AnafErrors.Unavailable);
        }
    }

    public async Task<Result<IReadOnlyList<string>>> ValidateAsync(string xml, CancellationToken cancellationToken)
    {
        using StringContent content = XmlContent(xml);
        try
        {
            using HttpResponseMessage response = await http.PostAsync(Validator, content, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            return response.IsSuccessStatusCode ? ParseValidation(body) : Result.Failure<IReadOnlyList<string>>(AnafErrors.Http(response.StatusCode));
        }
        catch (Exception exception) when (IsTransport(exception, cancellationToken) || exception is JsonException)
        {
            logger.LogWarning(exception, "Validarea e-Factura a eșuat");
            return Result.Failure<IReadOnlyList<string>>(AnafErrors.Unavailable);
        }
    }

    internal static AnafUpload ParseUpload(string body)
    {
        XElement? root = Root(body);
        if (root is null)
        {
            return new(AnafUploadOutcome.Unknown, null, $"Răspuns ANAF neașteptat: {Cut(body)}");
        }

        string? uploadId = (string?)root.Attribute("index_incarcare");
        if ((string?)root.Attribute("ExecutionStatus") == "0" && !string.IsNullOrWhiteSpace(uploadId))
        {
            return new(AnafUploadOutcome.Received, uploadId);
        }

        return Errors(root) is { } errors
            ? new(AnafUploadOutcome.Refused, null, errors)
            : new(AnafUploadOutcome.Unknown, null, $"Răspuns ANAF neașteptat: {Cut(body)}");
    }

    internal static Result<AnafUploadStatus> ParseStatus(string body)
    {
        XElement? root = Root(body);
        string? state = (string?)root?.Attribute("stare");
        string? download = (string?)root?.Attribute("id_descarcare");
        string? error = root is null ? null : Errors(root);
        return state switch
        {
            "ok" => new AnafUploadStatus(AnafUploadState.Accepted, download),
            "nok" => new AnafUploadStatus(AnafUploadState.Rejected, download, error),
            "in prelucrare" => new AnafUploadStatus(AnafUploadState.Processing),
            { } other when other.StartsWith("XML cu erori", StringComparison.OrdinalIgnoreCase) => new AnafUploadStatus(AnafUploadState.Rejected, download, other),
            _ => Result.Failure<AnafUploadStatus>(AnafErrors.Business(error ?? $"răspuns neașteptat: {Cut(body)}")),
        };
    }

    internal static Result<IReadOnlyList<string>> ParseValidation(string body)
    {
        using var json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;
        if (root.TryGetProperty("stare", out JsonElement state) && state.GetString() == "ok")
        {
            return Result.Success<IReadOnlyList<string>>([]);
        }

        List<string> errors = [];
        if (root.TryGetProperty("Messages", out JsonElement messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement message in messages.EnumerateArray())
            {
                if (message.TryGetProperty("message", out JsonElement text) && text.GetString() is { } value)
                {
                    errors.Add(value);
                }
            }
        }

        return errors.Count > 0
            ? Result.Success<IReadOnlyList<string>>(errors)
            : Result.Failure<IReadOnlyList<string>>(AnafErrors.Business($"răspuns neașteptat: {Cut(body)}"));
    }

    private static string Base(bool testEnvironment) => testEnvironment ? TestBase : ProductionBase;

    private static StringContent XmlContent(string xml)
    {
        var content = new StringContent(xml, new UTF8Encoding(false));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        return content;
    }

    private static bool IsTransport(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException || exception is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    private static string? Errors(XElement root)
    {
        List<string> messages = [.. root.Elements()
            .Where(e => e.Name.LocalName is "Errors" or "Error")
            .Select(e => (string?)e.Attribute("errorMessage"))
            .OfType<string>()];
        return messages.Count == 0 ? null : string.Join(" ", messages);
    }

    private static XElement? Root(string body)
    {
        try
        {
            using var text = new StringReader(body);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string Cut(string value) => value.Length <= 300 ? value : value[..300];
}

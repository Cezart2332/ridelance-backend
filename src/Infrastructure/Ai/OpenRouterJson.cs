using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace Infrastructure.Ai;

/// <summary>
/// Partea comună a apelurilor către OpenRouter: trimiterea cererii și scoaterea JSON-ului din
/// răspuns.
/// </summary>
/// <remarks>
/// Extrasă când a apărut al doilea consumator (generatorul de text, lângă analizorul de
/// documente). Erau aceleași patruzeci de linii de două ori — inclusiv detalii ușor de uitat la
/// copiere, cum e faptul că modelele întorc uneori JSON-ul învelit în ```-uri, deși li s-a cerut
/// obiect curat.
/// </remarks>
internal static class OpenRouterJson
{
    /// <summary>Cererea a fost refuzată ca formă; o variantă mai simplă poate trece.</summary>
    public const string BadRequestCode = "Ai.BadRequest";

    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Trimite un payload de chat completions și întoarce corpul brut al răspunsului.</summary>
    public static async Task<Result<string>> SendAsync(
        HttpClient httpClient,
        OpenRouterOptions config,
        object payload,
        ILogger logger,
        string context,
        CancellationToken cancellationToken)
    {
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{config.BaseUrl.TrimEnd('/')}/chat/completions");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
        httpRequest.Headers.Add("HTTP-Referer", "https://ridelance.ro");
        httpRequest.Headers.Add("X-Title", "RIDElance");
        httpRequest.Content = new StringContent(
            JsonSerializer.Serialize(payload, SerializerOptions),
            Encoding.UTF8,
            "application/json");

        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(httpRequest, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Mesajul furnizorului (schemă, fișier, model) e singurul care spune ce n-a plăcut cererii.
                string? reason = ProviderMessage(body);
                logger.LogWarning(
                    "OpenRouter a răspuns cu {StatusCode} pentru {Context}: {Reason}",
                    (int)response.StatusCode,
                    context,
                    reason ?? "fără mesaj");
                return Result.Failure<string>(Error.Failure(
                    response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity ? BadRequestCode : "Ai.RequestFailed",
                    $"OpenRouter a răspuns cu status {(int)response.StatusCode}{(reason is null ? string.Empty : $": {reason}")}."));
            }

            return Result.Success(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException &&
                                   !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Apelul către OpenRouter a eșuat pentru {Context}.", context);
            return Result.Failure<string>(Error.Failure(
                "Ai.RequestFailed",
                "Apelul către serviciul AI a eșuat."));
        }
    }

    /// <summary>
    /// Trimite cererea și, dacă furnizorul o refuză ca formă (400), încearcă pe rând variantele mai simple.
    /// Orice altă eroare (cheie, limită, rețea) nu se repară schimbând cererea.
    /// </summary>
    public static async Task<Result<string>> SendVariantsAsync(
        HttpClient httpClient,
        OpenRouterOptions config,
        IReadOnlyList<object> variants,
        ILogger logger,
        string context,
        CancellationToken cancellationToken)
    {
        var result = Result.Failure<string>(Error.Failure("Ai.RequestFailed", "Nicio cerere de trimis."));
        foreach (object payload in variants)
        {
            result = await SendAsync(httpClient, config, payload, logger, context, cancellationToken);
            if (result.IsSuccess || result.Error.Code != BadRequestCode)
            {
                return result;
            }
        }

        return result;
    }

    /// <summary>
    /// Mesajul din corpul unei erori OpenRouter: al furnizorului (<c>metadata.raw</c>), altfel cel general.
    /// Tăiat scurt: ajunge pe ecranul adminului.
    /// </summary>
    internal static string? ProviderMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("error", out JsonElement error) || error.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? message = Text(error, "message");
            if (error.TryGetProperty("metadata", out JsonElement metadata) && metadata.ValueKind == JsonValueKind.Object && Text(metadata, "raw") is { } raw)
            {
                message = RawMessage(raw) ?? message;
            }

            return string.IsNullOrWhiteSpace(message) ? null : Cut(message.ReplaceLineEndings(" ").Trim().TrimEnd('.'));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? RawMessage(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object
                ? Text(error, "message")
                : null;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Cut(string value) => value.Length <= 300 ? value : value[..300];

    /// <summary>Scoate conținutul primului mesaj din răspuns, curățat de garduri de cod.</summary>
    public static Result<string> ExtractContent(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            string? content = document.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            return string.IsNullOrWhiteSpace(content)
                ? Result.Failure<string>(Error.Failure("Ai.EmptyResponse", "Serviciul AI a returnat un răspuns gol."))
                : Result.Success(StripCodeFences(content));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            return Result.Failure<string>(Error.Failure(
                "Ai.InvalidResponse",
                "Răspunsul serviciului AI nu a putut fi interpretat."));
        }
    }

    /// <summary>
    /// Scoate ```-urile în care unele modele învelesc JSON-ul, chiar și cu <c>json_object</c> cerut.
    /// </summary>
    private static string StripCodeFences(string content)
    {
        string trimmed = content.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        int firstNewline = trimmed.IndexOf('\n', StringComparison.Ordinal);
        if (firstNewline < 0)
        {
            return trimmed;
        }

        trimmed = trimmed[(firstNewline + 1)..];
        int closingFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        return closingFence >= 0 ? trimmed[..closingFence].Trim() : trimmed.Trim();
    }
}

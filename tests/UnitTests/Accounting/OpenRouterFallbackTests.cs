using System.Net;
using System.Text.Json;
using Application.Abstractions.Ai;
using Application.Accounting;
using Infrastructure.Accounting;
using Infrastructure.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Citirea documentelor când furnizorul AI refuză cererea (400): variante mai simple și mesajul lui real.</summary>
public sealed class OpenRouterFallbackTests
{
    private const string Reading =
        "{\"document_type\":\"PLATFORM_REPORT\",\"platform\":\"BOLT\",\"confidence\":0.9,\"customer_name\":null,\"customer_tax_id\":null," +
        "\"fields\":{\"currency\":\"RON\",\"commission_amount\":367.13,\"fare_total\":3552.70},\"source_snippets\":{\"commission_amount\":\"367,13\",\"fare_total\":\"\"}}";

    [Fact]
    public async Task A_refused_schema_is_retried_without_it()
    {
        using var http = new Server(HttpStatusCode.BadRequest, HttpStatusCode.OK);

        DocumentExtractionResult result = (await Extract(http)).Value;

        result.Fields.CommissionAmount.ShouldBe(367.13m);
        result.Fields.Amount.ShouldBe(3552.70m);
        // Fragmentul gol înseamnă lipsă.
        result.SourceSnippets.Keys.ShouldBe(["commissionAmount"]);
        http.Formats.ShouldBe(["json_schema", "json_object"]);
        http.HasFile.ShouldBe([true, true]);
    }

    [Fact]
    public async Task A_refused_file_is_read_from_its_text()
    {
        using var http = new Server(HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.OK);

        (await Extract(http)).IsSuccess.ShouldBeTrue();

        http.HasFile.ShouldBe([true, true, false]);
    }

    [Fact]
    public async Task The_provider_message_reaches_the_admin()
    {
        using var http = new Server(HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest);

        Result<DocumentExtractionResult> result = await Extract(http);

        result.Error.Description.ShouldBe("OpenRouter a răspuns cu status 400: The specified schema is too complex.");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Other_errors_are_not_retried(HttpStatusCode status)
    {
        using var http = new Server(status);

        (await Extract(http)).IsFailure.ShouldBeTrue();

        http.Formats.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("nu e json", null)]
    [InlineData("{}", null)]
    [InlineData("{\"error\":{\"message\":\"Bad model.\"}}", "Bad model")]
    [InlineData("{\"error\":{\"message\":\"Provider returned error\",\"metadata\":{\"raw\":\"plain text\"}}}", "plain text")]
    public void The_message_is_read_from_any_error_body(string body, string? message) =>
        OpenRouterJson.ProviderMessage(body).ShouldBe(message);

    private static async Task<Result<DocumentExtractionResult>> Extract(Server server)
    {
        using var client = new HttpClient(server, disposeHandler: false);
        return await new OpenRouterDocumentExtractor(
                client, Options.Create(new OpenRouterOptions { ApiKey = "test" }), Options.Create(new AccountingOptions()), NullLogger<OpenRouterDocumentExtractor>.Instance)
            .ExtractAsync(new DocumentExtractionRequest([1, 2, 3], "application/pdf", "raport.pdf", "Comision 367,13", "2026-11"), CancellationToken.None);
    }

    private sealed class Server(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int _next;

        public List<string> Formats { get; } = [];
        public List<bool> HasFile { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Formats.Add(payload.RootElement.GetProperty("response_format").GetProperty("type").GetString()!);
            HasFile.Add(payload.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().Any(part => part.GetProperty("type").GetString() == "file"));
            HttpStatusCode status = statuses[_next++];
            string body = status == HttpStatusCode.OK
                ? JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = Reading } } } })
                : JsonSerializer.Serialize(new
                {
                    error = new
                    {
                        message = "Provider returned error",
                        metadata = new { raw = JsonSerializer.Serialize(new { error = new { message = "The specified schema is too complex." } }) },
                    },
                });
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}

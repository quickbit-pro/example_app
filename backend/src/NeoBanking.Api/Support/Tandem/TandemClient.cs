using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NeoBanking.Infrastructure.Tandem;

namespace NeoBanking.Api.Support.Tandem;

public sealed record TandemEndUser(string Id, string? Name, string? Email);

/// <summary>Opens a ticket; Tandem posts <see cref="Body"/> as the thread's first message.</summary>
public sealed record TandemCreateRequest(
    string RequestId, string What, string Body, string Importance, string? Service,
    TandemEndUser? EndUser, IReadOnlyDictionary<string, string>? Metafields);

public sealed record TandemPostMessage(
    string RequestId, string Body, string ParentMessageId,
    TandemEndUser? EndUser, IReadOnlyDictionary<string, string>? Metafields);

public sealed record TandemRequestCreated(string SubmissionId, string MessageId);
public sealed record TandemMessageRef(string Id, string? ParentMessageId);

public sealed class TandemApiException(HttpStatusCode statusCode, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>The key is missing, expired or revoked, or its conversation is gone. Nothing will send until it is fixed.</summary>
    public bool IsCredentialProblem => StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    public bool IsRateLimited => StatusCode == HttpStatusCode.TooManyRequests;

    /// <summary>Tandem refused this content; sending it again cannot succeed.</summary>
    public bool IsPermanent => StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict
        or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity;
}

public interface ITandemClient
{
    Task<TandemRequestCreated> CreateRequestAsync(TandemCreateRequest request, CancellationToken cancellationToken);
    Task<string> PostMessageAsync(TandemPostMessage message, CancellationToken cancellationToken);
    /// <summary>Null when the message does not exist or is not visible to this key.</summary>
    Task<TandemMessageRef?> GetMessageAsync(string messageId, CancellationToken cancellationToken);
}

/// <summary>
/// Tandem External Conversation API. Tandem rejects unknown body fields, so only documented fields
/// are sent and nulls are left out. Every write carries a requestId, which makes a retry return the
/// original instead of posting twice.
/// </summary>
public sealed class TandemClient(HttpClient http, IOptions<TandemOptions> options) : ITandemClient
{
    private const string BasePath = "api/external/conversation";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<TandemRequestCreated> CreateRequestAsync(TandemCreateRequest request, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(HttpMethod.Post, $"{BasePath}/requests", request, cancellationToken);
        var root = document!.RootElement;
        var messageId = Text(root, "messageId");
        var submissionId = Text(root, "submissionId") ?? Text(root, "id");
        if (messageId is null || submissionId is null)
            throw new TandemApiException(HttpStatusCode.BadGateway, "Tandem returned a ticket without a submission or message id.");
        return new TandemRequestCreated(submissionId, messageId);
    }

    public async Task<string> PostMessageAsync(TandemPostMessage message, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(HttpMethod.Post, $"{BasePath}/messages", message, cancellationToken);
        return Text(document!.RootElement, "id")
            ?? throw new TandemApiException(HttpStatusCode.BadGateway, "Tandem returned a message without an id.");
    }

    public async Task<TandemMessageRef?> GetMessageAsync(string messageId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Get, $"{BasePath}/messages/{Uri.EscapeDataString(messageId)}", null, cancellationToken, notFoundIsNull: true);
        if (document is null) return null;
        var id = Text(document.RootElement, "id");
        return id is null ? null : new TandemMessageRef(id, Text(document.RootElement, "parentMessageId"));
    }

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool notFoundIsNull = false)
    {
        var settings = options.Value;
        if (!settings.CanSend) throw new InvalidOperationException("Tandem is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(settings.BaseUrl!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);

        using var response = await http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new TandemApiException(response.StatusCode, $"Tandem answered {(int)response.StatusCode}: {ErrorText(text)}");
        try { return JsonDocument.Parse(text); }
        catch (JsonException)
        {
            throw new TandemApiException(HttpStatusCode.BadGateway, "Tandem returned a response that is not JSON.");
        }
    }

    // Tandem errors are { "error": "...", "code"?: "..." }. Only that text is kept, never the raw body.
    private static string ErrorText(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var error = Text(document.RootElement, "error");
            var code = Text(document.RootElement, "code");
            var text = code is null ? error : $"{error} ({code})";
            if (!string.IsNullOrWhiteSpace(text)) return text.Length <= 300 ? text : text[..300];
        }
        catch (JsonException) { }
        return "no error detail";
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;
}

using Soenneker.SendGrid.OpenApiClientUtil.Abstract;
using Soenneker.SendGrid.OpenApiClient;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Serialization.Json;
using Soenneker.SendGrid.OpenApiClient.Models;
using Soenneker.SendGrid.OpenApiClient.Tsg_mc_contacts_v3.V3.Marketing.Contacts;
using System.Text.Json;
using Soenneker.SendGrid.Contacts.Abstract;
using Soenneker.SendGrid.Contacts.Requests;
using System.Threading.Tasks;
using Soenneker.Utils.Json;
using System.Collections.Generic;
using Soenneker.Extensions.Enumerable.String;
using Soenneker.SendGrid.Contacts.Responses;
using Soenneker.Utils.Retry;
using System;
using System.Linq;
using System.IO;
using System.Threading;
using Soenneker.Utils.Random;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Soenneker.Extensions.Enumerable;
using Soenneker.Extensions.ValueTask;
using Soenneker.Extensions.Task;

namespace Soenneker.SendGrid.Contacts;

public sealed class SendGridContactsUtil : ISendGridContactsUtil
{
    private static readonly Action<ILogger, string?, string?, Exception?> _logWait =
        LoggerMessage.Define<string?, string?>(LogLevel.Information, default, "*** WaitForSendGridContact *** Verifying email ({email}) for list ({listId})");
    private static readonly Action<ILogger, string?, double, int, Exception?> _logRetry =
        LoggerMessage.Define<string?, double, int>(LogLevel.Debug, default, "*** InternalWaitOnSendGridContact *** Failed to find SendGrid contact ({email}). Trying again in {delay}s ... count: {retryCount}", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string?, Exception?> _logFailed =
        LoggerMessage.Define<string?>(LogLevel.Critical, default, "*** WaitForSendGridContact *** Failed to wait on lead contact creation ({email}), there may be an issue");

    private readonly ISendGridOpenApiClientUtil _sendGridOpenApiClientUtil;
    private readonly ILogger<SendGridContactsUtil> _logger;
    private readonly string _contactsUrl;
    private readonly string _searchUrl;
    private readonly string _searchEmailsUrl;

    public SendGridContactsUtil(ISendGridOpenApiClientUtil sendGridOpenApiClientUtil, ILogger<SendGridContactsUtil> logger, IConfiguration configuration)
    {
        _sendGridOpenApiClientUtil = sendGridOpenApiClientUtil;
        _logger = logger;
        _contactsUrl = $"{(configuration["SendGrid:ClientBaseUrl"] ?? "https://api.sendgrid.com").TrimEnd('/')}/v3/marketing/contacts";
        _searchUrl = _contactsUrl + "/search";
        _searchEmailsUrl = _searchUrl + "/emails";
    }

    public async ValueTask<SendGridContactsJobResponse> AddOrUpdate(SendGridContactsRequest request, CancellationToken cancellationToken = default)
    {
        byte[] json = JsonUtil.SerializeToUtf8Bytes(request, LibraryJsonContext.Get<SendGridContactsRequest>());

        ContactsRequestBuilder contacts = await GetContacts(cancellationToken).NoSync();
        cancellationToken.ThrowIfCancellationRequested();
        IParseNode root = new JsonParseNode(JsonElement.Parse(json));
        UpdateContactRequest payload = root.GetObjectValue(UpdateContactRequest.CreateFromDiscriminatorValue)!;
        UpdateContact202Response? response = await contacts.WithUrl(_contactsUrl).PutAsync(payload, cancellationToken: cancellationToken).NoSync();
        if (response?.JobId is { } jobId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SendGridContactsJobResponse { JobId = jobId };
        }

        return await DeserializeBody<SendGridContactsJobResponse>(response, cancellationToken).NoSync();
    }

    public async ValueTask<SendGridContactGetResponse?> AddAndWait(SendGridContactsRequest request, CancellationToken cancellationToken = default)
    {
        SendGridContactsJobResponse _ = await AddOrUpdate(request, cancellationToken).NoSync();

        string? listId = request.ListIds?.FirstOrDefault();

        SendGridContactGetResponse? waitResponse = await WaitForSendGridContact(request.Contacts.First().Email, listId, cancellationToken).NoSync();
        return waitResponse;
    }

    private async ValueTask<SendGridContactGetResponse?> WaitForSendGridContact(string email, string? listId = null, CancellationToken cancellationToken = default)
    {
        _logWait(_logger, email, listId, null);

        await Task.Delay(15000, cancellationToken).NoSync();

        try
        {
            var retryPolicy = new RetryPolicy(5, Backoff.Custom(static attempt => TimeSpan.FromSeconds(5 + Math.Pow(2, attempt))
                + TimeSpan.FromMilliseconds(RandomUtil.Next(0, 3000))))
            {
                OnRetry = retry =>
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logRetry(_logger, email, retry.Delay.TotalSeconds, retry.AttemptNumber + 1, retry.Exception);
                    return default;
                }
            };

            return await retryPolicy.RunAsync(token => InternalWaitOnSendGridContact(email, listId, token), cancellationToken).NoSync();
        }
        catch (Exception e)
        {
            _logFailed(_logger, email, e);
        }

        return null;
    }

    private async ValueTask<SendGridContactGetResponse> InternalWaitOnSendGridContact(string email, string? listId = null, CancellationToken cancellationToken = default)
    {
        SendGridContactsSearchResponse? response = await Search(email, listId, cancellationToken).NoSync();

        if (response == null)
            throw new Exception("Failed to find SendGrid contact");

        if (response.Result.IsNullOrEmpty())
            throw new Exception("Failed to find SendGrid contact");

        _logger.LogDebug("Found SendGrid contact! Exiting wait loop");

        SendGridContactGetResponse? result = response.Result.FirstOrDefault();

        if (result == null)
            throw new Exception("Failed to find SendGrid contact");

        return result;
    }

    public async ValueTask<SendGridContactsJobResponse> Delete(List<string> ids, CancellationToken cancellationToken = default)
    {
        string commaSeparatedIds = ids.ToCommaSeparatedString();

        ContactsRequestBuilder contacts = await GetContacts(cancellationToken).NoSync();
        DeleteContact202Response? response = await contacts.WithUrl($"{_contactsUrl}?ids={Uri.EscapeDataString(commaSeparatedIds)}")
            .DeleteAsync(cancellationToken: cancellationToken).NoSync();
        return await DeserializeBody<SendGridContactsJobResponse>(response, cancellationToken).NoSync();
    }

    public async ValueTask<SendGridContactsJobResponse> DeleteAll(CancellationToken cancellationToken = default)
    {
        ContactsRequestBuilder contacts = await GetContacts(cancellationToken).NoSync();
        DeleteContact202Response? response = await contacts.WithUrl($"{_contactsUrl}?delete_all_contacts=true")
            .DeleteAsync(cancellationToken: cancellationToken).NoSync();
        return await DeserializeBody<SendGridContactsJobResponse>(response, cancellationToken).NoSync();
    }

    public async ValueTask<SendGridContactGetResponse> Get(string id, CancellationToken cancellationToken = default)
    {
        ContactsRequestBuilder contacts = await GetContacts(cancellationToken).NoSync();
        var response = await contacts[id].WithUrl($"{_contactsUrl}/{Uri.EscapeDataString(id)}")
            .GetAsync(cancellationToken: cancellationToken).NoSync();
        return await DeserializeBody<SendGridContactGetResponse>(response, cancellationToken).NoSync();
    }

    public async ValueTask<SendGridContactsSearchResponse> Search(string email, string? listId = null, CancellationToken cancellationToken = default)
    {
        string query = listId is null
            ? $"email = '{email}'"
            : $"email = '{email}' AND CONTAINS(list_ids, '{listId}')";

        ContactsRequestBuilder contacts = await GetContacts(cancellationToken).NoSync();
        SearchContact200Response? response = await contacts.Search.WithUrl(_searchUrl)
            .PostAsync(new SearchContactRequest { Query = query }, cancellationToken: cancellationToken).NoSync();
        return await DeserializeBody<SendGridContactsSearchResponse>(response, cancellationToken).NoSync();
    }

    public async ValueTask<SendGridContactsSearchResponse> Get(List<string> emails, CancellationToken cancellationToken = default)
    {
        ContactsRequestBuilder contacts = await GetContacts(cancellationToken).NoSync();
        ListContactByEmail200Response? response = await contacts.Search.Emails.WithUrl(_searchEmailsUrl)
            .PostAsync(new ListContactByEmailRequest { Emails = emails }, cancellationToken: cancellationToken).NoSync();

        using var writer = new JsonSerializationWriter();
        writer.WriteObjectValue(null, response ?? throw new InvalidOperationException("SendGrid returned an empty response body."));
        await using Stream stream = writer.GetSerializedContent();
        cancellationToken.ThrowIfCancellationRequested();
        using JsonDocument document = stream is MemoryStream { Position: 0 } memory && memory.TryGetBuffer(out ArraySegment<byte> buffer)
            ? JsonDocument.Parse(buffer.AsMemory())
            : await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).NoSync();
        var result = new List<SendGridContactGetResponse>();

        if (document.RootElement.TryGetProperty("result", out JsonElement results))
        {
            result.EnsureCapacity(results.GetPropertyCount());
            foreach (JsonProperty entry in results.EnumerateObject())
            {
                if (entry.Value.TryGetProperty("contact", out JsonElement contact) && contact.ValueKind == JsonValueKind.Object)
                    result.Add(contact.Deserialize(LibraryJsonContext.Get<SendGridContactGetResponse>())!);
            }
        }

        return new SendGridContactsSearchResponse { Result = result, ContactCount = result.Count };
    }

    private async ValueTask<ContactsRequestBuilder> GetContacts(CancellationToken cancellationToken)
    {
        SendGridOpenApiClient client = await _sendGridOpenApiClientUtil.Get(cancellationToken).NoSync();
        // Override the merged specification's document prefix with the actual SendGrid API route.
        return client.Tsg_mc_contacts_v3.V3.Marketing.Contacts;
    }

    private async ValueTask<T> DeserializeBody<T>(IParsable? response, CancellationToken cancellationToken)
    {
        if (response is null)
            throw new InvalidOperationException("SendGrid returned an empty response body.");

        using var writer = new JsonSerializationWriter();
        writer.WriteObjectValue(null, response);
        await using Stream stream = writer.GetSerializedContent();
        return (await JsonUtil.Deserialize<T>(stream, LibraryJsonContext.Get<T>(), _logger, cancellationToken).NoSync())!;
    }
}

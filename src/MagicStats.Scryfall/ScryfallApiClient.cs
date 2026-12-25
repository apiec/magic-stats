using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MagicStats.Scryfall.Models;

public sealed class ScryfallApiClient(HttpClient httpClient)
{
    private const string SearchUrl =
        "cards/search?q=is%3Acommander+legal%3Acommander&unique=cards";

    private static readonly TimeSpan PageDelay =
        TimeSpan.FromMilliseconds(500);

    public async IAsyncEnumerable<Card?> GetCommanderCardsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        string? url = SearchUrl;

        while (url is not null)
        {
            using var response = await GetPageAsync(url, ct);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct);

                throw new HttpRequestException(
                    $"Scryfall API returned {(int)response.StatusCode} " +
                    $"{response.ReasonPhrase}: {error}",
                    null,
                    response.StatusCode);
            }

            await using var stream =
                await response.Content.ReadAsStreamAsync(ct);

            var page = await JsonSerializer.DeserializeAsync<SearchResponse<Card?>>(
                stream,
                JsonSerializerOptions.Default,
                ct);

            if (page is null)
            {
                throw new JsonException(
                    "Could not deserialize Scryfall search response.");
            }

            foreach (var card in page.Data)
            {
                yield return card;
            }

            if (!page.HasMore)
                yield break;

            url = page.NextPage
                  ?? throw new JsonException(
                      "Scryfall indicated more pages but next_page was missing.");

            // Stay comfortably below Scryfall's search API rate limit.
            await Task.Delay(PageDelay, ct);
        }
    }

    private async Task<HttpResponseMessage> GetPageAsync(
        string url,
        CancellationToken ct)
    {
        while (true)
        {
            var response = await httpClient.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            if (response.StatusCode != HttpStatusCode.TooManyRequests)
                return response;

            // Scryfall may temporarily block requests after a rate limit.
            var retryAfter = response.Headers.RetryAfter;

            var delay = retryAfter?.Delta
                ?? (retryAfter?.Date is { } date
                    ? date - DateTimeOffset.UtcNow
                    : TimeSpan.FromSeconds(30));

            response.Dispose();

            if (delay <= TimeSpan.Zero)
                delay = TimeSpan.FromSeconds(1);

            await Task.Delay(delay, ct);
        }
    }

    private sealed class SearchResponse<T>
    {
        [JsonPropertyName("data")]
        public List<T> Data { get; init; } = new();

        [JsonPropertyName("has_more")]
        public bool HasMore { get; init; }

        [JsonPropertyName("next_page")]
        public string? NextPage { get; init; }
    }
}
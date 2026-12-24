#nullable enable

using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// The three Channex calls ActivateProperties.aspx.cs made: create a property,
/// create a room type, create a rate plan, plus the delete it used in two
/// places. The URLs, the header and the JSON bodies are the page's own.
///
/// Two things are different, and both are bugs the page had rather than
/// behaviour anyone relied on:
///
///   * the page mutated DefaultRequestHeaders on a SHARED static HttpClient
///     before every call. Two requests overlapping meant one of them sent the
///     other's api key, or threw from the header collection mid-write. Headers
///     are set per request here instead, which is what HttpRequestMessage is
///     for.
///
///   * the page built its property JSON with string interpolation, so a
///     property whose name held a quote produced invalid JSON and the call
///     failed with no message. It is serialised properly here.
///
/// The client is static and never disposed, which is correct for HttpClient:
/// a new one per call exhausts sockets under load.
///
/// The class itself is static too. The master registers everything in
/// Services/ by convention, and a class it cannot construct fails that pass -
/// so Services/ holds only the interface, its implementation and static
/// helpers. The payload types this file uses live in Models/.
/// </summary>
internal static class ActivatePropertiesChannex
{
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(100)
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false
    };

    private static HttpRequestMessage Request(HttpMethod method, string url, string apiKey)
    {
        var request = new HttpRequestMessage(method, url);

        request.Headers.TryAddWithoutValidation("user-api-key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return request;
    }

    private static StringContent Body(object payload) =>
        new(JsonSerializer.Serialize(payload, Json), Encoding.UTF8, "application/json");

    /// <summary>
    /// jsonObject["data"]["id"] - ExtractPropertyIdFromResponse and
    /// ExtractPlanIdFromResponse were the same method twice.
    /// </summary>
    private static string? ExtractId(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json!);

            if (document.RootElement.TryGetProperty("data", out JsonElement data) &&
                data.TryGetProperty("id", out JsonElement id))
            {
                return id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : id.ToString();
            }
        }
        catch (JsonException)
        {
            // "Error extracting ID" - the page returned null here too
        }

        return null;
    }

    /// <summary>POST /api/v1/properties.</summary>
    internal static async Task<string?> CreatePropertyAsync(
        string baseUrl, string apiKey, ActivatePropertiesChannexProperty property,
        CancellationToken ct)
    {
        var payload = new
        {
            property = new
            {
                title = property.Title,
                email = property.Email,
                address = property.Address,
                phone = property.Phone,
                city = property.City,
                currency = property.Currency,
                property_type = "hotel"
            }
        };

        using HttpRequestMessage request =
            Request(HttpMethod.Post, baseUrl + "/api/v1/properties", apiKey);

        request.Content = Body(payload);

        using HttpResponseMessage response =
            await Client.SendAsync(request, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) return null;

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        return ExtractId(body);
    }

    /// <summary>POST /api/v1/room_types.</summary>
    internal static async Task<string?> CreateRoomTypeAsync(
        string baseUrl, string apiKey, string propertyId,
        ActivatePropertiesCategory category, CancellationToken ct)
    {
        var payload = new
        {
            room_type = new
            {
                property_id = propertyId,
                title = category.Title,
                count_of_rooms = category.CountOfRooms,
                occ_adults = category.Adults,
                occ_children = category.Children,
                occ_infants = category.Infants,
                default_occupancy = category.Adults,
                room_kind = "room"
            }
        };

        using HttpRequestMessage request =
            Request(HttpMethod.Post, baseUrl + "/api/v1/room_types", apiKey);

        request.Content = Body(payload);

        using HttpResponseMessage response =
            await Client.SendAsync(request, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) return null;

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        return ExtractId(body);
    }

    /// <summary>POST /api/v1/rate_plans.</summary>
    internal static async Task<string?> CreateRatePlanAsync(
        string baseUrl, string apiKey, string propertyId, string roomTypeId,
        int occupancy, ActivatePropertiesPlan plan, CancellationToken ct)
    {
        var payload = new
        {
            rate_plan = new
            {
                title = plan.PlanName,
                property_id = propertyId,
                room_type_id = roomTypeId,
                options = new[]
                {
                    new
                    {
                        occupancy,
                        is_primary = true,
                        rate = plan.Rate
                    }
                },
                currency = plan.Currency,
                sell_mode = "per_room",
                rate_mode = "manual"
            }
        };

        using HttpRequestMessage request =
            Request(HttpMethod.Post, baseUrl + "/api/v1/rate_plans", apiKey);

        request.Content = Body(payload);

        using HttpResponseMessage response =
            await Client.SendAsync(request, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) return null;

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        return ExtractId(body);
    }

    /// <summary>DELETE /api/v1/properties/{id}?force=true.</summary>
    internal static async Task<bool> DeletePropertyAsync(
        string baseUrl, string apiKey, string propertyId, CancellationToken ct)
    {
        using HttpRequestMessage request = Request(
            HttpMethod.Delete,
            baseUrl + "/api/v1/properties/" + Uri.EscapeDataString(propertyId) + "?force=true",
            apiKey);

        using HttpResponseMessage response =
            await Client.SendAsync(request, ct).ConfigureAwait(false);

        return response.IsSuccessStatusCode;
    }
}

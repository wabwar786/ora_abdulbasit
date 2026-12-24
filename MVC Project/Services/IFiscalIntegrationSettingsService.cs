#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Everything the Fiscal Integration Settings page does against the database
/// and against the hotel's own fiscal box.
///
/// The interface exists so the controller can take the service out of DI when
/// Program.cs happens to register it, and build its own when it does not -
/// which is what lets this module need NO line in Program.cs at all.
/// </summary>
public interface IFiscalIntegrationSettingsService
{
    /// <summary>The Property picker - every hotel, ordered by name.</summary>
    Task<List<FiscalIntegrationSettingsHotel>> GetHotelsAsync(CancellationToken ct = default);

    /// <summary>
    /// One hotel's network row and its integrations, in a single round trip.
    /// Returns an empty, non-null object when the hotel has nothing yet.
    /// </summary>
    Task<FiscalIntegrationSettingsData> GetAsync(string hotelId, CancellationToken ct = default);

    /// <summary>Save Hotel Network - the update-or-insert on HotelFiscalNetworkTB.</summary>
    Task<FiscalIntegrationSettingsResult> SaveNetworkAsync(
        FiscalIntegrationSettingsNetwork network, CancellationToken ct = default);

    /// <summary>
    /// Save Integration. IntegrationId 0 inserts, anything else updates that
    /// row - and only if it belongs to the hotel named in the same call.
    /// </summary>
    Task<FiscalIntegrationSettingsResult> SaveIntegrationAsync(
        FiscalIntegrationSettingsRow row, CancellationToken ct = default);

    /// <summary>Delete one integration, scoped to its hotel.</summary>
    Task<FiscalIntegrationSettingsResult> DeleteIntegrationAsync(
        string hotelId, int integrationId, CancellationToken ct = default);

    /// <summary>
    /// Test - a GET to the row's own health URL, built on the server from the
    /// hotel's network row. Never from a URL the browser sent.
    /// </summary>
    Task<FiscalIntegrationSettingsResult> TestAsync(
        string hotelId, int integrationId, CancellationToken ct = default);

    /// <summary>ErrorLogTB, the same row shape the other modules write.</summary>
    Task LogErrorAsync(Exception error, string userName, string ipAddress, string hotelId,
                       CancellationToken ct = default);
}

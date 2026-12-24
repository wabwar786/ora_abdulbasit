#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

// =============================================================================
//  Fiscal Integration Settings - every type this module uses.
//
//  ONE FILE ON PURPOSE. Five tiny classes in five files is five more paths that
//  can clash on merge, and nothing is gained by it. Every type name begins with
//  FiscalIntegrationSettings, so none of them can collide with a type that is
//  already in master or with one a future module adds.
// =============================================================================

/// <summary>One hotel in the Property picker. Read from HotelsSignUpTB.</summary>
public sealed class FiscalIntegrationSettingsHotel
{
    public string HotelId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// One row of HotelFiscalNetworkTB - the hotel's public IP, shared by its FBR
/// and PRA routes.
/// </summary>
public sealed class FiscalIntegrationSettingsNetwork
{
    public string HotelId { get; set; } = string.Empty;

    /// <summary>"http" or "https". Anything else is rejected before the save.</summary>
    public string Protocol { get; set; } = "http";

    public string StaticIp { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Notes { get; set; } = string.Empty;

    /// <summary>Empty when the hotel has no row yet.</summary>
    public string UpdatedAt { get; set; } = string.Empty;

    /// <summary>False when HotelFiscalNetworkTB has no row for this hotel.</summary>
    public bool Exists { get; set; }
}

/// <summary>
/// One row of HotelFiscalIntegrationTB. A hotel may have at most one FBR and
/// one PRA row - the same rule the Web Form enforced.
/// </summary>
public sealed class FiscalIntegrationSettingsRow
{
    public int IntegrationId { get; set; }
    public string HotelId { get; set; } = string.Empty;

    /// <summary>"FBR" or "PRA", normalised on the way in and on the way out.</summary>
    public string Authority { get; set; } = string.Empty;

    public int ExternalPort { get; set; }
    public string PosId { get; set; } = string.Empty;
    public string InvoicePath { get; set; } = string.Empty;
    public string HealthPath { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string DefaultItemCode { get; set; } = string.Empty;
    public string DefaultPctCode { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;

    /// <summary>
    /// protocol://ip:port + InvoicePath - the AWS Invoice URL column. Built on
    /// the server, from the hotel's own network row, exactly as the Web Form's
    /// BindIntegrations concatenated it. The browser never assembles it, so it
    /// cannot be talked into pointing somewhere else.
    /// </summary>
    public string InvoiceUrl { get; set; } = string.Empty;

    /// <summary>protocol://ip:port + HealthPath - what Test calls.</summary>
    public string HealthUrl { get; set; } = string.Empty;
}

/// <summary>Everything one hotel's screen needs, in one object.</summary>
public sealed class FiscalIntegrationSettingsData
{
    public string HotelId { get; set; } = string.Empty;
    public string HotelName { get; set; } = string.Empty;

    public FiscalIntegrationSettingsNetwork Network { get; set; } = new();
    public List<FiscalIntegrationSettingsRow> Integrations { get; } = new();

    /// <summary>Set instead of the data when the read failed.</summary>
    public string ErrorMessage { get; set; } = string.Empty;

    public bool HasError => ErrorMessage.Length > 0;
}

/// <summary>The whole page on first load.</summary>
public sealed class FiscalIntegrationSettingsViewModel
{
    public List<FiscalIntegrationSettingsHotel> Hotels { get; } = new();

    public FiscalIntegrationSettingsData Data { get; set; } = new();

    /// <summary>Set when the page itself could not open (read failure, refusal).</summary>
    public string ErrorMessage { get; set; } = string.Empty;

    public bool HasError => ErrorMessage.Length > 0;
}

/// <summary>
/// The answer to every write and to Test. One shape for all of them, so the
/// page has one way of reading a reply and one way of showing it.
/// </summary>
public sealed class FiscalIntegrationSettingsResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Which field the operator has to fix, when it is one field.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>Filled by Test: the status line it got back.</summary>
    public string Detail { get; set; } = string.Empty;

    public static FiscalIntegrationSettingsResult Good(string message) =>
        new() { Ok = true, Message = message };

    public static FiscalIntegrationSettingsResult Good(string message, string detail) =>
        new() { Ok = true, Message = message, Detail = detail };

    public static FiscalIntegrationSettingsResult Bad(string message) =>
        new() { Ok = false, Message = message };

    public static FiscalIntegrationSettingsResult Bad(string message, string field) =>
        new() { Ok = false, Message = message, Field = field };

    public static FiscalIntegrationSettingsResult Bad(string message, string field, string detail) =>
        new() { Ok = false, Message = message, Field = field, Detail = detail };
}

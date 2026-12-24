#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IHotelSignUpService
{
    /// <summary>Countries and currencies, both in one round trip.</summary>
    Task<(List<HotelSignUpOption> Countries, List<HotelSignUpOption> Currencies)>
        GetListsAsync(CancellationToken ct = default);

    /// <summary>The cities of one country, or every city when none is given.</summary>
    Task<List<HotelSignUpOption>> GetCitiesAsync(string country, CancellationToken ct = default);

    /// <summary>
    /// True when neither the email nor the username is already taken - the
    /// legacy checkexistingaccount(), same query, same meaning.
    /// </summary>
    Task<bool> IsAvailableAsync(string email, string userName, CancellationToken ct = default);

    /// <summary>
    /// Creates the property. Every insert the Web Forms page did, in the same
    /// order, inside one transaction.
    /// </summary>
    Task<HotelSignUpResult> CreateAsync(
        HotelSignUpForm form, string logoPath, string imagePath,
        string systemName, string ipAddress, CancellationToken ct = default);

    Task LogErrorAsync(Exception error, string hotelId, string userName, CancellationToken ct = default);
}

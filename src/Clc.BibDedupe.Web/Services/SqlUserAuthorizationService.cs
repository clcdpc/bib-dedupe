using System;
using System.Collections.Generic;
using Clc.BibDedupe.Web.Authorization;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Clc.BibDedupe.Web.Services;

public class SqlUserAuthorizationService(IConfiguration config, IMemoryCache cache) : IUserAuthorizationService
{
    private readonly string? _connectionString = config.GetConnectionString("BibDedupeDb");

    private const string Query = "exec clcdb.BibDedupe.GetClaims @Email";

    public async Task<bool> IsAuthorizedAsync(string email)
    {
        var claims = await GetClaimsAsync(email);
        return claims.Contains(UserRoles.Access) || claims.Contains(UserRoles.Administrator);
    }

    public async Task<IReadOnlyCollection<string>> GetClaimsAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(email))
        {
            return Array.Empty<string>();
        }

        var cachedClaims = await cache.GetOrCreateAsync($"UserClaims_{email.ToLowerInvariant()}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);

            await using var conn = new SqlConnection(_connectionString);
            var claims = await conn.QueryAsync<string>(Query, new { Email = email });
            return (IReadOnlyCollection<string>)claims.AsList();
        });

        return cachedClaims ?? Array.Empty<string>();
    }

}

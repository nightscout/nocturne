using System.Data.Common;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>The failure a database that is down raises, as Npgsql's <c>NpgsqlException</c> does.</summary>
internal sealed class StoreOutage() : DbException("the database is down");

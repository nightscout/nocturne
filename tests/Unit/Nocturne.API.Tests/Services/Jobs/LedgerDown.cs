using System.Data.Common;

namespace Nocturne.API.Tests.Services.Jobs;

/// <summary>A database failure, which is what a ledger call throws when the database cannot answer.</summary>
internal sealed class LedgerDown() : DbException("The database refused.");

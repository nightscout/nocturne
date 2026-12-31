using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>Adds the hidden copies to what a read action answers, when the request asks for them.</summary>
internal static class CopyNamingReads
{
    internal static async Task<ActionResult<PaginatedResponse<T>>> NamingCopiesAsync<T>(
        this Task<ActionResult<PaginatedResponse<T>>> read, ICopyNamingRepository<T> repository, bool asked, CancellationToken ct)
        where T : class, IStandsForCopies
    {
        var answer = await read;
        if (asked && answer.Result is OkObjectResult { Value: PaginatedResponse<T> page })
            await repository.NameCopiesAsync([.. page.Data], ct);
        return answer;
    }

    internal static async Task<ActionResult<T>> NamingCopiesAsync<T>(
        this Task<ActionResult<T>> read, ICopyNamingRepository<T> repository, bool asked, CancellationToken ct)
        where T : class, IStandsForCopies
    {
        var answer = await read;
        if (asked && answer.Result is OkObjectResult { Value: T record })
            await repository.NameCopiesAsync([record], ct);
        return answer;
    }
}

using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Moves the <c>enteredBy</c> the decomposer stored as a temp basal's <c>app</c> into the kept field
    /// <see cref="TempBasalUploadedFields"/> reads it from, and clears <c>app</c>, which now holds only
    /// the uploaded <c>app</c>. Such a row is one with a legacy id whose <c>app</c> equals its
    /// <c>device</c>: the decomposer stored <c>enteredBy</c> in both. A row that already keeps an
    /// <c>enteredBy</c> was written since, so its <c>app</c> is the uploaded one and stays.
    /// </summary>
    /// <remarks>
    /// The served treatment is unchanged, so <c>sys_updated_at</c> is left as it is. Each tenant is
    /// walked a page at a time (<see cref="PagedTenantSql"/>). A moved row no longer matches, so running
    /// it again changes nothing.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Moves the enteredBy of temp basals that have a legacy id from the app column into additional_properties. Both serve the same enteredBy; no insulin, carbs, time, duration or rate and no identity column changes.")]
    public partial class MoveTempBasalEnteredByOutOfApp : Migration
    {
        internal const int PageSize = 20_000;

        internal static string UpSql { get; } = PagedTenantSql.ForTempBasals("""
            UPDATE temp_basals
            SET additional_properties = COALESCE(additional_properties, '{}'::jsonb)
                    || jsonb_build_object('enteredBy', app),
                app = NULL
            WHERE tenant_id = t.id
              AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
              AND legacy_id IS NOT NULL AND app = device
              AND additional_properties -> 'enteredBy' IS NULL;
            """, PageSize);

        /// <summary>
        /// Gives every decomposer row the <c>app</c> the code before this migration wrote: the kept
        /// <c>enteredBy</c>, or none.
        /// </summary>
        internal static string DownSql { get; } = PagedTenantSql.ForTempBasals("""
            UPDATE temp_basals
            SET app = additional_properties ->> 'enteredBy',
                additional_properties = CASE
                    WHEN additional_properties ? 'enteredBy'
                        THEN NULLIF(additional_properties - 'enteredBy', '{}'::jsonb)
                    ELSE additional_properties
                END
            WHERE tenant_id = t.id
              AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
              AND legacy_id IS NOT NULL
              AND (app IS NOT NULL OR additional_properties -> 'enteredBy' IS NOT NULL);
            """, PageSize);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UpSql, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DownSql, suppressTransaction: true);
        }
    }
}

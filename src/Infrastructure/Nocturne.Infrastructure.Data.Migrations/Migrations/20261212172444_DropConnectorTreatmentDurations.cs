using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Ships the startup pass that drops the uploaded duration from the treatment rows the Nightscout connector stored (temp_basals, state_spans, profile_activations), a rewrite of existing rows. An older version still serving stores the key again on the rows its connector publishes, and serves them with the uploaded fraction until the next start of this build drops it.")]
    public partial class DropConnectorTreatmentDurations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}

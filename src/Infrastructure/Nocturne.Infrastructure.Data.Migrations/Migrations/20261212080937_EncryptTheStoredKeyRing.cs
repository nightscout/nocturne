using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Changes no schema. It ships the key ring pass of <c>DatabaseStartup</c> (<c>KeyRingProtection</c>), which,
    /// when <c>DATA_PROTECTION_KEY</c> is set, encrypts in place each Data Protection key stored unencrypted, so
    /// that <c>migration-plan</c> shows the change to the operator.
    /// </summary>
    [NotOverlapSafe("When DATA_PROTECTION_KEY is set, encrypts the Data Protection keys stored in data_protection_keys in place, under a decryptor an older version does not have. An older version that reloads its key ring, as it does on a start and once a day, cannot read any stored key: it makes a new one, and cannot read the TOTP secrets, the sign-in provider (OIDC) client secrets or the peer signing key until it stops.")]
    public partial class EncryptTheStoredKeyRing : Migration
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

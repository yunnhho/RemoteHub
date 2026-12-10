using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AuditAppendOnly : Migration
    {
        /// <summary>
        /// Append-only audit log: UPDATE always fails. DELETE only succeeds inside the retention purge batch
        /// (Audit.PurgeAsync), which sets SESSION_CONTEXT 'audit_purge_before'; the cutoff must be at least
        /// one day in the past and every deleted row must be older than it.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TRIGGER dbo.TR_AuditLogs_AppendOnly ON dbo.AuditLogs
                AFTER UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    IF NOT EXISTS (SELECT 1 FROM deleted) RETURN;
                    IF EXISTS (SELECT 1 FROM inserted)
                        THROW 51000, 'AuditLogs is append-only: UPDATE is not allowed.', 1;
                    DECLARE @before datetimeoffset = TRY_CONVERT(datetimeoffset, SESSION_CONTEXT(N'audit_purge_before'));
                    IF @before IS NULL OR @before > DATEADD(day, -1, SYSDATETIMEOFFSET())
                        THROW 51001, 'AuditLogs is append-only: DELETE is only allowed for the retention purge.', 1;
                    IF EXISTS (SELECT 1 FROM deleted WHERE At >= @before)
                        THROW 51002, 'AuditLogs purge may only delete rows older than the retention cutoff.', 1;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AuditLogs_AppendOnly;");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class SetupProcedures : Migration
    {
        /// <summary>Procedures called by ServerSetup (RemoteHub.Server.exe --setup). They run with the caller's rights.</summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE PROCEDURE dbo.usp_GrantServiceAccount @Account sysname
                AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @sql nvarchar(max);
                    IF SUSER_ID(@Account) IS NULL
                    BEGIN
                        SET @sql = N'CREATE LOGIN ' + QUOTENAME(@Account) + N' FROM WINDOWS';
                        EXEC sys.sp_executesql @sql;
                    END
                    IF USER_ID(@Account) IS NULL
                    BEGIN
                        SET @sql = N'CREATE USER ' + QUOTENAME(@Account) + N' FOR LOGIN ' + QUOTENAME(@Account);
                        EXEC sys.sp_executesql @sql;
                    END
                    SET @sql = N'ALTER ROLE db_owner ADD MEMBER ' + QUOTENAME(@Account);
                    EXEC sys.sp_executesql @sql;
                END
                """);
            // A relative file name goes to SQL Server's default backup folder.
            migrationBuilder.Sql("""
                CREATE PROCEDURE dbo.usp_BackupBeforeUpdate @FileName nvarchar(260)
                AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @db sysname = DB_NAME();
                    BACKUP DATABASE @db TO DISK = @FileName WITH INIT;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS dbo.usp_BackupBeforeUpdate;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS dbo.usp_GrantServiceAccount;");
        }
    }
}

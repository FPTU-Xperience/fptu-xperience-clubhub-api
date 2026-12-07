using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NotificationService.Migrations
{
    /// <inheritdoc />
    public partial class LaunchNotificationInbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    IF COL_LENGTH(N'dbo.Notifications', N'TargetPath') IS NULL
                        ALTER TABLE [dbo].[Notifications] ADD [TargetPath] nvarchar(200) NULL;

                    IF OBJECT_ID(N'[dbo].[NotificationReadReceipts]', N'U') IS NULL
                    BEGIN
                        CREATE TABLE [dbo].[NotificationReadReceipts] (
                            [UserId] int NOT NULL,
                            [NotificationId] int NOT NULL,
                            CONSTRAINT [PK_NotificationReadReceipts] PRIMARY KEY ([UserId], [NotificationId]),
                            CONSTRAINT [FK_NotificationReadReceipts_Notifications_NotificationId]
                                FOREIGN KEY ([NotificationId]) REFERENCES [dbo].[Notifications] ([Id]) ON DELETE CASCADE
                        );
                        CREATE INDEX [IX_NotificationReadReceipts_NotificationId]
                            ON [dbo].[NotificationReadReceipts] ([NotificationId]);
                    END;

                    -- Older deployments still require a timestamp even though the current inbox inserts only the two IDs.
                    IF EXISTS (
                        SELECT 1 FROM sys.columns
                        WHERE object_id = OBJECT_ID(N'[dbo].[NotificationReadReceipts]')
                            AND name = N'ReadAtUtc' AND is_nullable = 0 AND default_object_id = 0
                    )
                        EXEC(N'ALTER TABLE [dbo].[NotificationReadReceipts]
                            ADD CONSTRAINT [DF_NotificationReadReceipts_ReadAtUtc] DEFAULT (SYSUTCDATETIME()) FOR [ReadAtUtc];');
                    """);
                return;
            }

            migrationBuilder.AddColumn<string>(
                name: "TargetPath",
                table: "Notifications",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "NotificationReadReceipts",
                columns: table => new
                {
                    NotificationId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationReadReceipts", x => new { x.UserId, x.NotificationId });
                    table.ForeignKey(
                        name: "FK_NotificationReadReceipts_Notifications_NotificationId",
                        column: x => x.NotificationId,
                        principalTable: "Notifications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationReadReceipts_NotificationId",
                table: "NotificationReadReceipts",
                column: "NotificationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    IF OBJECT_ID(N'[dbo].[NotificationReadReceipts]', N'U') IS NOT NULL
                        AND COL_LENGTH(N'dbo.NotificationReadReceipts', N'ReadAtUtc') IS NULL
                        DROP TABLE [dbo].[NotificationReadReceipts];

                    IF COL_LENGTH(N'dbo.Notifications', N'TargetPath') IS NOT NULL
                        ALTER TABLE [dbo].[Notifications] DROP COLUMN [TargetPath];
                    """);
                return;
            }

            migrationBuilder.DropTable(
                name: "NotificationReadReceipts");

            migrationBuilder.DropColumn(
                name: "TargetPath",
                table: "Notifications");
        }
    }
}

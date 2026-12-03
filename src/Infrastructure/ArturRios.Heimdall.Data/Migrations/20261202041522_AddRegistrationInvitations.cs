using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <summary>
    ///     Introduces registration modes and registration invitations (FR-RI-01 to FR-RI-11): a scope's
    ///     <c>self_registration_enabled</c> becomes <c>registration_mode</c>, Heimdall gets its own mode in the
    ///     one-row <c>heimdall.system_settings</c>, and <c>heimdall.registration_invitation</c> holds the
    ///     invitations, its <c>public_id</c> joining the trigger family that guards the other trusted tables (#199).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Each scope's mode is mapped from the flag it replaces before the flag is dropped (FR-RI-07):
    ///         <c>true</c> becomes <c>OpenWithoutInvites</c> (1), today's behaviour; <c>false</c> becomes
    ///         <c>Closed</c> (0), except <c>false</c> with Google sign-in on, which becomes <c>InviteOnly</c> (2)
    ///         so that <c>ck_scope_google_requires_open_registration</c> holds without turning Google off. The
    ///         scope's checks are added only after that update, since a Google-on row would fail them while it
    ///         still read 0. <c>registration_invitation_url</c> starts null everywhere: the global link.
    ///     </para>
    ///     <para>
    ///         <c>system_settings</c> is created with its one row, <c>InviteOnly</c> (FR-RI-06): that is how
    ///         Heimdall is put on invite mode. Its checks keep it to <c>id = 1</c> and to modes 0 and 2.
    ///     </para>
    ///     <para>
    ///         <c>registration_invitation</c> starts empty. Deleting its scope deletes it; deleting the sender
    ///         sets <c>invited_by_person_id</c> to null. <c>ux_registration_invitation_open_address</c>, a partial
    ///         unique index over <c>(COALESCE(scope_id, 0), lower(email))</c> where neither <c>used_at</c> nor
    ///         <c>revoked_at</c> is set, holds one open invitation per target and address (FR-RI-08); it is raw
    ///         SQL because EF models neither the expression nor COALESCE (see <c>RegistrationInvitationDbMap</c>).
    ///         <c>public_id_is_unused()</c> is replaced by the same function with one more branch, and the two
    ///         row-level triggers bind it and <c>public_id_is_immutable()</c> to the new table.
    ///     </para>
    ///     <para>
    ///         Down drops the triggers, restores the function as <c>AddScopeOwnerInvitation</c> left it, drops
    ///         the two tables, and maps each mode back to the flag: <c>true</c> for the two modes open to
    ///         self-registration (1 and 3), <c>false</c> otherwise. Invitations and Heimdall's mode are lost.
    ///         A scope that is <c>InviteOnly</c> with Google sign-in on comes back as self-registration off with
    ///         Google on, which under the old model lets anyone with a Google account sign up to it — Google
    ///         sign-up had no code to ask for. Where that matters, turn the scope's Google sign-in off before
    ///         rolling back.
    ///     </para>
    /// </remarks>
    public partial class AddRegistrationInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "registration_mode",
                schema: "heimdall",
                table: "scope",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "registration_invitation_url",
                schema: "heimdall",
                table: "scope",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            // FR-RI-07: before the flag goes, and before the checks that a Google-on row reading 0 would fail.
            migrationBuilder.Sql(
                """
                UPDATE heimdall.scope SET registration_mode = CASE
                    WHEN self_registration_enabled THEN 1
                    WHEN google_sign_in_enabled THEN 2
                    ELSE 0
                END;
                """);

            migrationBuilder.AddCheckConstraint(
                name: "ck_scope_google_requires_open_registration",
                schema: "heimdall",
                table: "scope",
                sql: "NOT google_sign_in_enabled OR registration_mode <> 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_scope_registration_mode_known",
                schema: "heimdall",
                table: "scope",
                sql: "registration_mode BETWEEN 0 AND 3");

            migrationBuilder.DropColumn(
                name: "self_registration_enabled",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.CreateTable(
                name: "registration_invitation",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    public_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope_id = table.Column<long>(type: "bigint", nullable: true),
                    email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    invited_by_person_id = table.Column<long>(type: "bigint", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    used_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    failed_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    registered_person_public_id = table.Column<Guid>(type: "uuid", nullable: true),
                    registered_google_user_public_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_registration_invitation", x => x.id);
                    table.CheckConstraint("ck_registration_invitation_attempts", "failed_attempts BETWEEN 0 AND 5");
                    table.CheckConstraint("ck_registration_invitation_one_end", "used_at IS NULL OR revoked_at IS NULL");
                    table.ForeignKey(
                        name: "fk_registration_invitation_person_invited_by_person_id",
                        column: x => x.invited_by_person_id,
                        principalSchema: "heimdall",
                        principalTable: "person",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_registration_invitation_scope_scope_id",
                        column: x => x.scope_id,
                        principalSchema: "heimdall",
                        principalTable: "scope",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "system_settings",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false),
                    registration_mode = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_system_settings", x => x.id);
                    table.CheckConstraint("ck_system_settings_registration_mode", "registration_mode IN (0, 2)");
                    table.CheckConstraint("ck_system_settings_singleton", "id = 1");
                });

            // FR-RI-06: Heimdall starts invite-only.
            migrationBuilder.Sql(
                "INSERT INTO heimdall.system_settings (id, registration_mode, updated_at) VALUES (1, 2, now());");

            migrationBuilder.CreateIndex(
                name: "ix_registration_invitation_code_hash",
                schema: "heimdall",
                table: "registration_invitation",
                column: "code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_registration_invitation_invited_by_person_id",
                schema: "heimdall",
                table: "registration_invitation",
                column: "invited_by_person_id");

            migrationBuilder.CreateIndex(
                name: "ix_registration_invitation_public_id",
                schema: "heimdall",
                table: "registration_invitation",
                column: "public_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_registration_invitation_scope_id",
                schema: "heimdall",
                table: "registration_invitation",
                column: "scope_id");

            // FR-RI-08: one open invitation per target and address. Not in the model: EF expresses neither the
            // expression nor COALESCE (RegistrationInvitationDbMap, after PersonDbMap's email indexes).
            migrationBuilder.Sql(
                """
                CREATE UNIQUE INDEX ux_registration_invitation_open_address
                ON heimdall.registration_invitation (COALESCE(scope_id, 0), lower(email))
                WHERE used_at IS NULL AND revoked_at IS NULL;
                """);

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION heimdall.public_id_is_unused()
                RETURNS TRIGGER AS $$
                BEGIN
                    -- A new row may not take an id a row of another guarded table holds, soft-deleted
                    -- or not, nor one a hard delete tombstoned: the target rule clears a tombstoned id
                    -- that no identity holds, so any row on it would have its entries cleared. Its own
                    -- table is covered by its unique index on public_id.
                    IF EXISTS (
                        SELECT 1 FROM heimdall.person x
                        WHERE TG_TABLE_NAME <> 'person' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.google_user x
                        WHERE TG_TABLE_NAME <> 'google_user' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.scope x
                        WHERE TG_TABLE_NAME <> 'scope' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.application x
                        WHERE TG_TABLE_NAME <> 'application' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.application_credential x
                        WHERE TG_TABLE_NAME <> 'application_credential' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.scope_permission x
                        WHERE TG_TABLE_NAME <> 'scope_permission' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.role x
                        WHERE TG_TABLE_NAME <> 'role' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.pending_registration x
                        WHERE TG_TABLE_NAME <> 'pending_registration' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.scope_owner_invitation x
                        WHERE TG_TABLE_NAME <> 'scope_owner_invitation' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.registration_invitation x
                        WHERE TG_TABLE_NAME <> 'registration_invitation' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = NEW.public_id
                    ) THEN
                        RAISE EXCEPTION 'heimdall.% public_id is already used by another entity', TG_TABLE_NAME
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    -- A person or Google User may not take an id the audit trail names either, or a
                    -- hard-deleted entity's entries would become clearable through it. Only these two
                    -- tables: the target rule reads only them, and the tombstones, to tell a person's
                    -- id. A genuine new identity's own entries are written after its row.
                    IF TG_TABLE_NAME IN ('person', 'google_user') AND EXISTS (
                        SELECT 1 FROM heimdall.audit_log a WHERE a.target_id = NEW.public_id
                    ) THEN
                        RAISE EXCEPTION 'heimdall.% public_id is named by an audit entry', TG_TABLE_NAME
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);

            migrationBuilder.Sql(
                """
                CREATE TRIGGER registration_invitation_public_id_is_immutable
                BEFORE UPDATE ON heimdall.registration_invitation
                FOR EACH ROW EXECUTE FUNCTION heimdall.public_id_is_immutable();

                CREATE TRIGGER registration_invitation_public_id_is_unused
                BEFORE INSERT ON heimdall.registration_invitation
                FOR EACH ROW EXECUTE FUNCTION heimdall.public_id_is_unused();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS registration_invitation_public_id_is_unused ON heimdall.registration_invitation;
                DROP TRIGGER IF EXISTS registration_invitation_public_id_is_immutable ON heimdall.registration_invitation;
                """);

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION heimdall.public_id_is_unused()
                RETURNS TRIGGER AS $$
                BEGIN
                    -- A new row may not take an id a row of another guarded table holds, soft-deleted
                    -- or not, nor one a hard delete tombstoned: the target rule clears a tombstoned id
                    -- that no identity holds, so any row on it would have its entries cleared. Its own
                    -- table is covered by its unique index on public_id.
                    IF EXISTS (
                        SELECT 1 FROM heimdall.person x
                        WHERE TG_TABLE_NAME <> 'person' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.google_user x
                        WHERE TG_TABLE_NAME <> 'google_user' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.scope x
                        WHERE TG_TABLE_NAME <> 'scope' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.application x
                        WHERE TG_TABLE_NAME <> 'application' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.application_credential x
                        WHERE TG_TABLE_NAME <> 'application_credential' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.scope_permission x
                        WHERE TG_TABLE_NAME <> 'scope_permission' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.role x
                        WHERE TG_TABLE_NAME <> 'role' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.pending_registration x
                        WHERE TG_TABLE_NAME <> 'pending_registration' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.scope_owner_invitation x
                        WHERE TG_TABLE_NAME <> 'scope_owner_invitation' AND x.public_id = NEW.public_id
                        UNION ALL
                        SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = NEW.public_id
                    ) THEN
                        RAISE EXCEPTION 'heimdall.% public_id is already used by another entity', TG_TABLE_NAME
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    -- A person or Google User may not take an id the audit trail names either, or a
                    -- hard-deleted entity's entries would become clearable through it. Only these two
                    -- tables: the target rule reads only them, and the tombstones, to tell a person's
                    -- id. A genuine new identity's own entries are written after its row.
                    IF TG_TABLE_NAME IN ('person', 'google_user') AND EXISTS (
                        SELECT 1 FROM heimdall.audit_log a WHERE a.target_id = NEW.public_id
                    ) THEN
                        RAISE EXCEPTION 'heimdall.% public_id is named by an audit entry', TG_TABLE_NAME
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);

            migrationBuilder.DropTable(
                name: "registration_invitation",
                schema: "heimdall");

            migrationBuilder.DropTable(
                name: "system_settings",
                schema: "heimdall");

            migrationBuilder.DropCheckConstraint(
                name: "ck_scope_google_requires_open_registration",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropCheckConstraint(
                name: "ck_scope_registration_mode_known",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.AddColumn<bool>(
                name: "self_registration_enabled",
                schema: "heimdall",
                table: "scope",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql(
                "UPDATE heimdall.scope SET self_registration_enabled = registration_mode IN (1, 3);");

            migrationBuilder.DropColumn(
                name: "registration_invitation_url",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropColumn(
                name: "registration_mode",
                schema: "heimdall",
                table: "scope");
        }
    }
}

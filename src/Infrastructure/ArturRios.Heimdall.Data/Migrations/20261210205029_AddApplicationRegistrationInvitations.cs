using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <summary>
    ///     Applications that send registration invitations (UC-83, FR-AP-17, FR-RI-26): the permission on
    ///     <c>application</c>, the sending application on <c>registration_invitation</c>, and the acting application
    ///     on <c>audit_log</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>audit_log</c> is large and append-only. Its new column is nullable with no default, so adding it
    ///         changes only the catalogue and rewrites no row; the brief lock it takes is the one any
    ///         <c>ALTER TABLE</c> takes. <c>application</c> and <c>registration_invitation</c> are small, so the
    ///         constant default, the plain index and the check constraint (which every existing row passes, having
    ///         no sending application) are added directly.
    ///     </para>
    ///     <para>
    ///         <c>audit_log_attribution_clear_only()</c> is replaced so that <c>actor_application_id</c> is among the
    ///         columns that never change; otherwise the function is <c>AllowClearingErasedSubjectTarget</c>'s, which
    ///         Down restores verbatim.
    ///     </para>
    /// </remarks>
    public partial class AddApplicationRegistrationInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "invited_by_application_id",
                schema: "heimdall",
                table: "registration_invitation",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "actor_application_id",
                schema: "heimdall",
                table: "audit_log",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "can_send_registration_invitations",
                schema: "heimdall",
                table: "application",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "ix_registration_invitation_invited_by_application_id",
                schema: "heimdall",
                table: "registration_invitation",
                column: "invited_by_application_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_registration_invitation_one_sender",
                schema: "heimdall",
                table: "registration_invitation",
                sql: "invited_by_person_id IS NULL OR invited_by_application_id IS NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_registration_invitation_application_invited_by_application_",
                schema: "heimdall",
                table: "registration_invitation",
                column: "invited_by_application_id",
                principalSchema: "heimdall",
                principalTable: "application",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            // CREATE OR REPLACE keeps the trigger bound to the function; only the body changes.
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION heimdall.audit_log_attribution_clear_only()
                RETURNS TRIGGER AS $$
                DECLARE
                    actor_erased boolean;
                    target_is_person boolean;
                    target_erased boolean;
                    target_hard_deleted boolean;
                BEGIN
                    -- What happened is immutable. Checked first, so an attempt to rewrite it is
                    -- refused with that reason rather than a later one, and so created_at cannot be
                    -- moved to make a clearing look due. An acting application is part of what
                    -- happened: it is not a person, so nothing ever clears it.
                    IF NEW.id IS DISTINCT FROM OLD.id
                       OR NEW.public_id IS DISTINCT FROM OLD.public_id
                       OR NEW.action IS DISTINCT FROM OLD.action
                       OR NEW.succeeded IS DISTINCT FROM OLD.succeeded
                       OR NEW.failure_reason IS DISTINCT FROM OLD.failure_reason
                       OR NEW.created_at IS DISTINCT FROM OLD.created_at
                       OR NEW.actor_application_id IS DISTINCT FROM OLD.actor_application_id
                    THEN
                        RAISE EXCEPTION
                            'heimdall.audit_log is append-only: only the actor attribution and a person target may be cleared'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    -- The actor: unchanged, or cleared once due. Never reassigned, because a trail
                    -- that says somebody else acted is worse than one that does not say who did.
                    IF NEW.actor_person_id IS DISTINCT FROM OLD.actor_person_id
                       OR NEW.actor_role IS DISTINCT FROM OLD.actor_role
                    THEN
                        IF NEW.actor_person_id IS NOT NULL OR NEW.actor_role IS NOT NULL THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log actor attribution may be cleared but not reassigned'
                                USING ERRCODE = 'restrict_violation';
                        END IF;

                        SELECT EXISTS (
                            SELECT 1 FROM heimdall.person p
                            WHERE p.public_id = OLD.actor_person_id AND p.anonymised_at IS NOT NULL
                            UNION ALL
                            SELECT 1 FROM heimdall.google_user g
                            WHERE g.public_id = OLD.actor_person_id AND g.anonymised_at IS NOT NULL
                        ) INTO actor_erased;

                        IF NOT (actor_erased OR OLD.created_at <= now() - interval '30 days') THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log actor attribution is not yet due to be cleared'
                                USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;

                    -- The target: unchanged, or cleared once due, and only when it names a person,
                    -- on record or tombstoned. Anything else it can name is not personal data and
                    -- stays as recorded.
                    IF NEW.target_id IS DISTINCT FROM OLD.target_id THEN
                        IF NEW.target_id IS NOT NULL AND OLD.target_id IS NULL THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log target may be cleared but not set'
                                USING ERRCODE = 'restrict_violation';
                        END IF;

                        IF NEW.target_id IS NOT NULL THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log target may be cleared but not reassigned'
                                USING ERRCODE = 'restrict_violation';
                        END IF;

                        SELECT EXISTS (
                            SELECT 1 FROM heimdall.person p WHERE p.public_id = OLD.target_id
                            UNION ALL
                            SELECT 1 FROM heimdall.google_user g WHERE g.public_id = OLD.target_id
                        ) INTO target_is_person;

                        IF NOT target_is_person THEN
                            -- No row has the id. It may still have been a person's: a hard delete
                            -- tombstones the id before the row goes (#195). Tombstoned and gone means
                            -- the delete happened, so the target is due at once, at any age.
                            -- Anything else that resolves to nobody stays as recorded.
                            SELECT EXISTS (
                                SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = OLD.target_id
                            ) INTO target_hard_deleted;

                            IF NOT target_hard_deleted THEN
                                RAISE EXCEPTION
                                    'heimdall.audit_log target names no person and may not be cleared'
                                    USING ERRCODE = 'restrict_violation';
                            END IF;
                        ELSE
                            SELECT EXISTS (
                                SELECT 1 FROM heimdall.person p
                                WHERE p.public_id = OLD.target_id AND p.anonymised_at IS NOT NULL
                                UNION ALL
                                SELECT 1 FROM heimdall.google_user g
                                WHERE g.public_id = OLD.target_id AND g.anonymised_at IS NOT NULL
                            ) INTO target_erased;

                            IF NOT (target_erased OR OLD.created_at <= now() - interval '30 days') THEN
                                RAISE EXCEPTION
                                    'heimdall.audit_log target is not yet due to be cleared'
                                    USING ERRCODE = 'restrict_violation';
                            END IF;
                        END IF;
                    END IF;

                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to AllowClearingErasedSubjectTarget's function, before the column it names goes.
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION heimdall.audit_log_attribution_clear_only()
                RETURNS TRIGGER AS $$
                DECLARE
                    actor_erased boolean;
                    target_is_person boolean;
                    target_erased boolean;
                    target_hard_deleted boolean;
                BEGIN
                    -- What happened is immutable. Checked first, so an attempt to rewrite it is
                    -- refused with that reason rather than a later one, and so created_at cannot be
                    -- moved to make a clearing look due.
                    IF NEW.id IS DISTINCT FROM OLD.id
                       OR NEW.public_id IS DISTINCT FROM OLD.public_id
                       OR NEW.action IS DISTINCT FROM OLD.action
                       OR NEW.succeeded IS DISTINCT FROM OLD.succeeded
                       OR NEW.failure_reason IS DISTINCT FROM OLD.failure_reason
                       OR NEW.created_at IS DISTINCT FROM OLD.created_at
                    THEN
                        RAISE EXCEPTION
                            'heimdall.audit_log is append-only: only the actor attribution and a person target may be cleared'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    -- The actor: unchanged, or cleared once due. Never reassigned, because a trail
                    -- that says somebody else acted is worse than one that does not say who did.
                    IF NEW.actor_person_id IS DISTINCT FROM OLD.actor_person_id
                       OR NEW.actor_role IS DISTINCT FROM OLD.actor_role
                    THEN
                        IF NEW.actor_person_id IS NOT NULL OR NEW.actor_role IS NOT NULL THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log actor attribution may be cleared but not reassigned'
                                USING ERRCODE = 'restrict_violation';
                        END IF;

                        SELECT EXISTS (
                            SELECT 1 FROM heimdall.person p
                            WHERE p.public_id = OLD.actor_person_id AND p.anonymised_at IS NOT NULL
                            UNION ALL
                            SELECT 1 FROM heimdall.google_user g
                            WHERE g.public_id = OLD.actor_person_id AND g.anonymised_at IS NOT NULL
                        ) INTO actor_erased;

                        IF NOT (actor_erased OR OLD.created_at <= now() - interval '30 days') THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log actor attribution is not yet due to be cleared'
                                USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;

                    -- The target: unchanged, or cleared once due, and only when it names a person,
                    -- on record or tombstoned. Anything else it can name is not personal data and
                    -- stays as recorded.
                    IF NEW.target_id IS DISTINCT FROM OLD.target_id THEN
                        IF NEW.target_id IS NOT NULL AND OLD.target_id IS NULL THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log target may be cleared but not set'
                                USING ERRCODE = 'restrict_violation';
                        END IF;

                        IF NEW.target_id IS NOT NULL THEN
                            RAISE EXCEPTION
                                'heimdall.audit_log target may be cleared but not reassigned'
                                USING ERRCODE = 'restrict_violation';
                        END IF;

                        SELECT EXISTS (
                            SELECT 1 FROM heimdall.person p WHERE p.public_id = OLD.target_id
                            UNION ALL
                            SELECT 1 FROM heimdall.google_user g WHERE g.public_id = OLD.target_id
                        ) INTO target_is_person;

                        IF NOT target_is_person THEN
                            -- No row has the id. It may still have been a person's: a hard delete
                            -- tombstones the id before the row goes (#195). Tombstoned and gone means
                            -- the delete happened, so the target is due at once, at any age.
                            -- Anything else that resolves to nobody stays as recorded.
                            SELECT EXISTS (
                                SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = OLD.target_id
                            ) INTO target_hard_deleted;

                            IF NOT target_hard_deleted THEN
                                RAISE EXCEPTION
                                    'heimdall.audit_log target names no person and may not be cleared'
                                    USING ERRCODE = 'restrict_violation';
                            END IF;
                        ELSE
                            SELECT EXISTS (
                                SELECT 1 FROM heimdall.person p
                                WHERE p.public_id = OLD.target_id AND p.anonymised_at IS NOT NULL
                                UNION ALL
                                SELECT 1 FROM heimdall.google_user g
                                WHERE g.public_id = OLD.target_id AND g.anonymised_at IS NOT NULL
                            ) INTO target_erased;

                            IF NOT (target_erased OR OLD.created_at <= now() - interval '30 days') THEN
                                RAISE EXCEPTION
                                    'heimdall.audit_log target is not yet due to be cleared'
                                    USING ERRCODE = 'restrict_violation';
                            END IF;
                        END IF;
                    END IF;

                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_registration_invitation_application_invited_by_application_",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropIndex(
                name: "ix_registration_invitation_invited_by_application_id",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropCheckConstraint(
                name: "ck_registration_invitation_one_sender",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropColumn(
                name: "invited_by_application_id",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropColumn(
                name: "actor_application_id",
                schema: "heimdall",
                table: "audit_log");

            migrationBuilder.DropColumn(
                name: "can_send_registration_invitations",
                schema: "heimdall",
                table: "application");
        }
    }
}

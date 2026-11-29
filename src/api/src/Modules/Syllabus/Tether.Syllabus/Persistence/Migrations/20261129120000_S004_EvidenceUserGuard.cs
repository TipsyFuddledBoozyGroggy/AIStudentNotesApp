using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tether.Syllabus.Persistence.Migrations
{
    /// <summary>
    /// account.v1 section 3 "Evidence guard" (LD-2026-11-29 (2)), the Syllabus half of Lectures M011. decision_audit and creation_counters get a
    /// foreign key to identity.users that is DEFERRABLE INITIALLY DEFERRED with NO ACTION (no cascade): the audit still survives a syllabus or
    /// course delete (PO-20aw); a row written for an erased user fails at its commit; a user delete that skips syllabus.purge_evidence fails at
    /// commit. First, under the purge switch, it deletes rows whose user no longer exists (left by earlier raw-SQL user deletes), so the
    /// constraints are added VALIDATED. Both tables already have an index leading with user_id (ix_decision_audit_user_time, the counters'
    /// primary key). Hand-written raw SQL like S002 (no model change). Down drops the constraints only; it does not bring deleted rows back.
    /// </summary>
    [DbContext(typeof(SyllabusDbContext))]
    [Migration("20261129120000_S004_EvidenceUserGuard")]
    internal partial class S004_EvidenceUserGuard : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                SELECT set_config('syllabus.evidence_purge', 'on', true);
                DELETE FROM syllabus.decision_audit a WHERE NOT EXISTS (SELECT 1 FROM identity.users u WHERE u.id = a.user_id);
                DELETE FROM syllabus.creation_counters c WHERE NOT EXISTS (SELECT 1 FROM identity.users u WHERE u.id = c.user_id);
                SELECT set_config('syllabus.evidence_purge', 'off', true);

                ALTER TABLE syllabus.decision_audit ADD CONSTRAINT fk_decision_audit_user_id
                    FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED;
                ALTER TABLE syllabus.creation_counters ADD CONSTRAINT fk_creation_counters_user_id
                    FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE syllabus.creation_counters DROP CONSTRAINT IF EXISTS fk_creation_counters_user_id;
                ALTER TABLE syllabus.decision_audit DROP CONSTRAINT IF EXISTS fk_decision_audit_user_id;
                """);
        }
    }
}

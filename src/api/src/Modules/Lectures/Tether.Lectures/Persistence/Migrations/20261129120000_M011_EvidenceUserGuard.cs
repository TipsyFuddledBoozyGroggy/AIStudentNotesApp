using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tether.Lectures.Persistence.Migrations
{
    /// <summary>
    /// account.v1 section 3 "Evidence guard" (LD-2026-11-29 (2)). The three content-free evidence tables get a foreign key to identity.users that
    /// is DEFERRABLE INITIALLY DEFERRED with NO ACTION (no cascade): evidence still survives a lecture or course delete (PO-20aw), because the user
    /// row stays; an evidence row written for an erased user fails at its commit; and a user delete that skips lectures.purge_evidence fails at
    /// commit, so erasure is all or nothing. The check runs at commit, so "delete the user, then purge" in one transaction passes.
    /// <para>First, under the purge switch, it deletes evidence whose user no longer exists (left by earlier raw-SQL user deletes; PO-20aw says
    /// such rows go with the account), so the constraints are added VALIDATED. Order matters: consent_events reference consent_records, so the
    /// events go first. Migrations run at start-up; a test migrates a database seeded with such orphans. The commit-time check of a user delete
    /// uses the existing indexes that lead with user_id (M005 ix_consent_records_user_course, ix_consent_events_user_session, ix_audit_events_user_time;
    /// AER-08). Hand-written raw SQL like M006 (no model change).</para>
    /// <para>Down drops the constraints only; it does not bring deleted orphans back.</para>
    /// </summary>
    [DbContext(typeof(LecturesDbContext))]
    [Migration("20261129120000_M011_EvidenceUserGuard")]
    internal partial class M011_EvidenceUserGuard : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                SELECT set_config('lectures.evidence_purge', 'on', true);
                DELETE FROM lectures.audit_events e WHERE NOT EXISTS (SELECT 1 FROM identity.users u WHERE u.id = e.user_id);
                DELETE FROM lectures.consent_events e WHERE NOT EXISTS (SELECT 1 FROM identity.users u WHERE u.id = e.user_id);
                SELECT set_config('lectures.evidence_purge', 'off', true);
                DELETE FROM lectures.consent_records r WHERE NOT EXISTS (SELECT 1 FROM identity.users u WHERE u.id = r.user_id);

                ALTER TABLE lectures.consent_records ADD CONSTRAINT fk_consent_records_user_id
                    FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED;
                ALTER TABLE lectures.consent_events ADD CONSTRAINT fk_consent_events_user_id
                    FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED;
                ALTER TABLE lectures.audit_events ADD CONSTRAINT fk_audit_events_user_id
                    FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE lectures.audit_events DROP CONSTRAINT fk_audit_events_user_id;
                ALTER TABLE lectures.consent_events DROP CONSTRAINT fk_consent_events_user_id;
                ALTER TABLE lectures.consent_records DROP CONSTRAINT fk_consent_records_user_id;
                """);
        }
    }
}

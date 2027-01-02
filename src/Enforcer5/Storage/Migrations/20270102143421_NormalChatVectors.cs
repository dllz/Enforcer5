using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <summary>
    /// <c>message_embeddings.purpose</c> may be <c>normal</c>: a sample of established members' messages, what ordinary talk in a
    /// group looks like (<c>NormalChat</c>). By hand, as the table is (see <see cref="Embeddings"/>): only where it exists.
    /// </summary>
    public partial class NormalChatVectors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('message_embeddings') IS NULL THEN RETURN; END IF;
    ALTER TABLE message_embeddings DROP CONSTRAINT message_embeddings_purpose_check;
    ALTER TABLE message_embeddings ADD CONSTRAINT message_embeddings_purpose_check CHECK (purpose IN ('newcomer', 'decision', 'normal'));
    CREATE INDEX message_embeddings_normal_idx ON message_embeddings (group_id, embedded_at) WHERE purpose = 'normal';
END $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('message_embeddings') IS NULL THEN RETURN; END IF;
    DROP INDEX message_embeddings_normal_idx;
    DELETE FROM message_embeddings WHERE purpose = 'normal';
    ALTER TABLE message_embeddings DROP CONSTRAINT message_embeddings_purpose_check;
    ALTER TABLE message_embeddings ADD CONSTRAINT message_embeddings_purpose_check CHECK (purpose IN ('newcomer', 'decision'));
END $$;");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGitCredentialHost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "host",
                table: "git_credentials",
                type: "character varying(270)",
                maxLength: 270,
                nullable: true);

            // Existing credentials keep working where their host is beyond doubt: every application that uses one is on the same server.
            migrationBuilder.Sql("""
                WITH urls AS (
                    SELECT g.git_credential_id AS id,
                           CASE WHEN g.repository_url ~* '^[a-z]+://' THEN lower(split_part(g.repository_url, '://', 1)) ELSE 'ssh' END AS scheme,
                           CASE WHEN g.repository_url ~* '^[a-z]+://'
                                THEN lower(substring(g.repository_url from '^[A-Za-z]+://(?:[^@/?#]*@)?([^/?#@]+)'))
                                ELSE lower(substring(g.repository_url from '^[^@/:]+@([^:/]+):'))
                           END AS authority
                    FROM git_sources g
                    JOIN workloads w ON w.id = g.application_id AND w.deleted_at IS NULL
                    WHERE g.git_credential_id IS NOT NULL
                ), hosts AS (
                    SELECT id,
                           CASE WHEN scheme = 'http' THEN 'http://' ELSE '' END
                           || rtrim(regexp_replace(authority, CASE scheme WHEN 'https' THEN ':443$' WHEN 'http' THEN ':80$' WHEN 'ssh' THEN ':22$' ELSE ':9418$' END, ''), '.') AS host
                    FROM urls
                    WHERE authority IS NOT NULL
                )
                UPDATE git_credentials AS c SET host = s.host
                FROM (SELECT id, min(host) AS host FROM hosts GROUP BY id HAVING count(DISTINCT host) = 1) AS s
                WHERE c.id = s.id;

                -- Unused credentials of the two hosted providers.
                UPDATE git_credentials AS c SET host = CASE lower(c.provider) WHEN 'github' THEN 'github.com' ELSE 'gitlab.com' END
                WHERE c.host IS NULL AND lower(c.provider) IN ('github', 'gitlab')
                  AND NOT EXISTS (SELECT 1 FROM git_sources g JOIN workloads w ON w.id = g.application_id AND w.deleted_at IS NULL WHERE g.git_credential_id = c.id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "host",
                table: "git_credentials");
        }
    }
}

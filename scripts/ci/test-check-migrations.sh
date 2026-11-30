#!/usr/bin/env bash
set -euo pipefail

lint="$(cd "$(dirname "$0")" && pwd)/check-migrations.sh"
fixture="$(mktemp -d "${TMPDIR:-/tmp}/migration-lint.XXXXXXXX")"
trap '[[ $(basename "$fixture") == migration-lint.* ]] && rm -rf -- "$fixture"' EXIT
cd "$fixture"
git init -q
git config user.name migration-lint-test
git config user.email migration-lint-test@example.invalid
git commit --allow-empty -qm baseline
git tag baseline

path=Transcendence.Service/Migrations
prepare() {
  git checkout -q -B test-case baseline
  mkdir -p "$path"
  cat > "$path/000001_Fixture.cs"
  git add "$path/000001_Fixture.cs"
  git commit -qm fixture
}

expect_pass() {
  BASE_REF=baseline bash "$lint"
}

expect_failure() {
  local output
  if output=$(BASE_REF=baseline bash "$lint" 2>&1); then
    echo "Expected the hot-table DDL lint to fail."
    exit 1
  fi
  if [[ "$output" != *"$1"* ]]; then
    printf '%s\n' "$output"
    exit 1
  fi
}

prepare <<'EOF'
migrationBuilder.CreateIndex(
    name: "IX_Matches_Date",
    table: "Matches",
    columns: new[] { "MatchDate", "Id" })
    .Annotation("Npgsql:CreatedConcurrently", true);
migrationBuilder.CreateIndex(name: "IX_Other", table: "Other", column: "Id");
EOF
expect_pass

prepare <<'EOF'
migrationBuilder.CreateIndex(name: "IX_Matches_Date", table: "Matches", column: "MatchDate");
migrationBuilder.CreateIndex(name: "IX_Other", table: "Other", column: "Id")
    .Annotation("Npgsql:CreatedConcurrently", true);
EOF
expect_failure 'Adds a blocking index on a hot table'

prepare <<'EOF'
migrationBuilder.CreateIndex(name: "IX_Matches_Date", table: "Matches", column: "MatchDate")
    .Annotation("Npgsql:CreatedConcurrently", false);
EOF
expect_failure 'Adds a blocking index on a hot table'

prepare <<'EOF'
migrationBuilder.CreateIndex(name: "IX_Timeline", table: "MatchTimelineFetchStates", column: "LastSuccessAtUtc");
EOF
expect_failure 'Adds a blocking index on a hot table'

prepare <<'EOF'
migrationBuilder.CreateIndex(name: "IX_BuildLab", table: "BuildLabOptionStats", column: "Patch")
    .Annotation("Npgsql:CreatedConcurrently", true);
migrationBuilder.AddColumn<DateTime>(name: "Added", table: "Matches", defaultValueSql: "clock_timestamp()");
EOF
expect_failure 'Adds a column with a SQL default'

echo "Migration safety lint regression cases passed."

# Contributing

Never include real working hours or people's names in issues or screenshots. Report security problems as described in
[SECURITY.md](SECURITY.md), not in public issues.

## Setup

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), exactly the version in `global.json`, because the
locked package versions follow it. The browser test needs Google Chrome; set `TS_TEST_BROWSER=msedge` for Edge.

```bash
dotnet run --project src/Timesheet     # http://localhost:5080, with the sample data
```

## Before a pull request

```bash
dotnet build                                  # warnings are errors
dotnet format --verify-no-changes
dotnet test --solution Timesheet.slnx
dotnet run scripts/check-licenses.cs
```

Run the tests on PostgreSQL too:

```bash
docker run -d --name timesheet-pg -e POSTGRES_PASSWORD=test -p 127.0.0.1:55439:5432 postgres:18-alpine
TS_TEST_POSTGRES="Host=127.0.0.1;Port=55439;Username=postgres;Password=test" dotnet test --solution Timesheet.slnx
docker rm -f timesheet-pg
```

After a change to the pages, take the screenshots again in both languages, and look at them:

```bash
for language in en fi; do
  SAMPLE_DATA=true DEFAULT_LANGUAGE=$language HTTP_PORT=8081 docker compose -p pictures up -d --build --wait
  dotnet run scripts/screenshots.cs http://localhost:8081 $language
  docker compose -p pictures down -v
done
```

## Guidelines

The lasting rules of the app, for people and for AI agents, are in
[.github/copilot-instructions.md](.github/copilot-instructions.md); [AGENTS.md](AGENTS.md) points to the same file.

- Rules and permissions belong in `src/Timesheet/Work`, never only in a page, and need tests.
- Store UTC, convert with `ZoneClock`, and test both daylight-saving changes.
- A change to the data model needs a migration for both databases:
  `dotnet ef migrations add <Name> --project src/Timesheet --context SqliteTimesheetDbContext --output-dir Migrations/Sqlite`,
  and the same with `PostgresTimesheetDbContext` and `Migrations/Postgres`.
- Add every text to both `Localization/en.json` and `Localization/fi.json`.
- The Content Security Policy blocks inline styles and scripts. Use `wwwroot/app.css`.
- Do not log names, descriptions or email addresses, and do not add external services, fonts or analytics.
- Use only permissively licensed packages. `scripts/check-licenses.cs` runs in CI. **PDFsharp stays at 6.2.4:** later
  versions are AGPL.
- Update [CHANGELOG.md](CHANGELOG.md) under *Unreleased*.

## Releases

Maintainers update `VERSION`, move the *Unreleased* changelog entries under the new version, add
`.github/release-notes-vX.Y.Z.md`, and push a `vX.Y.Z` tag after the changes are merged. The release workflow tests,
builds the packages for each platform, and publishes the GitHub release and the container image.

Contributions are licensed under the [MIT License](LICENSE).

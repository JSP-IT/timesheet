# Instructions for developers and AI agents

Timesheet records working time and its weekly approval: ASP.NET Core and Blazor Server on .NET 10, with SQLite or
PostgreSQL. It is one of the Business Suite apps.

## Build and test

```bash
dotnet run --project src/Timesheet     # http://localhost:5080, with the sample data
dotnet build                           # warnings are errors
dotnet format --verify-no-changes
dotnet test --solution Timesheet.slnx
dotnet run scripts/check-licenses.cs
```

The tests run on PostgreSQL too: see [CONTRIBUTING.md](../CONTRIBUTING.md).

## Lasting rules

- **Works alone**: every feature works with the app's own accounts, without the suite or any other service.
- **Several organizations** (`ORGANIZATIONS_PATH`) run as applications of their own in one process, in `src/Timesheet/Hosting`. Never keep
  anything that belongs to an organization in a static field or read it from the environment of the process: everybody
  would share it. A new setting of an organization goes to the lists in `OrganizationSettings.cs` too.
- **Operating modes**: standalone, server, isolated and suite-integrated. Do not add an offline or browser-only mode, a
  PWA, a command-line tool or a synchronization without a decision by the maintainers.
- **One gate for outbound connections**: every request goes through `IHttpClientFactory`, whose clients all have
  `Suite/OutboundGate.cs` (set in `TimesheetApp.cs`). Never make an `HttpClient` by hand. The handlers of single sign-on have
  clients of their own, so they are not registered at all when `ISOLATED_MODE=true`. `IsolatedModeTests` checks this.
- **Data**: the app owns time entries, weeks and approvals, projects, teams and its own customers. It has no shared
  database and never writes to another app. A customer or a project from another app is copied once with a link to
  it, or only linked; there is no two-way synchronization, and linking never touches entries, weeks or approvals. If the
  app ever sends records to another app, it must go one way, with stable ids and an idempotency key.
- **Integrations are optional**, off without their setting, and never advertised before they exist. When the other app is
  away, the page says so and the work goes on.
- **Rules and permissions** belong in `src/Timesheet/Work`, checked on the server for every action, never only in a page.
- **Nobody approves their own week**, and the entries of a locked week do not change. The database refuses it too.
- **No** telemetry, external services, CDNs or web fonts. The Content Security Policy blocks inline styles and scripts.
- **Personal data**: do not log names, descriptions or email addresses.
- **Texts** in Finnish and English, always both: `Localization/en.json` and `Localization/fi.json`.
- **Accessibility**: labels, keyboard use, never colour alone. Check the light and dark themes and a phone's width.
- **Time**: store UTC and test both daylight-saving changes.

## In the same change

- Tests, migrations for both databases when the model changes, and a line under *Unreleased* in
  [CHANGELOG.md](../CHANGELOG.md).
- When a mode, a setting or an integration changes: the README sections *Operating Modes and Deployment Options* and
  *Integrations with other JSP-IT applications* with their tables, [docs/api.md](../docs/api.md), and the suite's registry
  (`internal/modules` in [jsp-business-suite](https://github.com/JSP-IT/jsp-business-suite)).
- Commit messages are plain English sentences, with no `Co-authored-by` or AI attribution lines.

## Rules of the whole suite

- [New app checklist](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/new-app-checklist.md)
- [Operating modes](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/operating-modes.md)
- [Data ownership](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/data-ownership.md)
- [Integration contract](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/integration.md)

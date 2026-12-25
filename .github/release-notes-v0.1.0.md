First release of JSP-Timesheet (Finnish: JSP-Tuntikirjaus), a self-hosted application for recording working time. People record their hours or run a timer and submit the week; a supervisor approves it and exports it as CSV or PDF. In Finnish and English.

## Highlights

- **Time entries** with a start and an end or only a duration, by project and customer, billable or not, and a **timer** that keeps running on the server.
- **Checks**: no overlapping entries, no time in the future, and correct hours when the clocks change.
- **Weekly approval**: submit, withdraw, approve, return with a reason and reopen. A submitted week is locked, and nobody decides on their own week.
- **Reports** of a week as CSV and PDF, and an **audit log** that cannot be edited.
- **Self-hosted**: a Docker image and Compose files, SQLite by default, PostgreSQL supported. No external services or telemetry, and an **isolated mode** without any outbound connections.
- **Integrations**: optional single sign-on (OpenID Connect) and the JSP-IT Business Suite endpoints.

## Good to know

- JSP-Timesheet does not calculate pay, overtime or flexitime, and does not check that working hours follow the law or a collective agreement.
- There is no automatic deletion of old records yet.
- Single sign-on and the suite endpoints are tested with a simulated provider, not yet with a Keycloak server or the suite itself.

## Getting started

```bash
git clone --branch v0.1.0 https://github.com/JSP-IT/timesheet.git
cd timesheet
docker compose up -d
```

Open http://localhost:8080 on the same computer and create the administrator's account. See the [README](https://github.com/JSP-IT/timesheet/blob/v0.1.0/README.md) for sample data, configuration, PostgreSQL, single sign-on and backups.

## Downloads

`timesheet-v0.1.0-<platform>.zip` packages for Linux (x64, Arm64), Windows (x64) and macOS (Apple silicon) include the .NET runtime; nothing else needs to be installed. Check them against `SHA256SUMS`. The container image is `ghcr.io/jsp-it/timesheet:0.1.0` (or `:0.1`).

See the [changelog](https://github.com/JSP-IT/timesheet/blob/main/CHANGELOG.md) for details.

JSP-Timesheet 0.1.1 fixes a security problem in the sign-in. Updating is recommended for everyone whose installation others can reach.

## Security

- A sign-in link whose return address had a tab after the first slash could send the person to another site after a genuine sign-in, because browsers leave the tab out of an address. Return addresses with control characters now lead to the start page. The link gave no access to the application or its data.

## Changed

- The suite's example data has the same people and customers as in the other apps, and supervisors lead the example team, so that they can try approving weeks.
- The sample data is in the default language: Finnish or English.

## Upgrading

Replace the image or the package and restart. No new settings and no database changes. JSP-IT Business Suite uses the image tag `:0.1`, so `docker compose pull && docker compose up -d` there brings this version.

## Downloads

`timesheet-v0.1.1-<platform>.zip` packages for Linux (x64, Arm64), Windows (x64) and macOS (Apple silicon) include the .NET runtime; nothing else needs to be installed. Check them against `SHA256SUMS`. The container image is `ghcr.io/jsp-it/timesheet:0.1.1` (or `:0.1`).

See the [changelog](https://github.com/JSP-IT/timesheet/blob/main/CHANGELOG.md) for details.

Timesheet 0.5.0 shows on the week the days that a person is away. Staff Manager 0.4.0 or later tells them.

## Added

- **Absences on the week.** With the new setting `SUITE_ABSENCES_URL`, a week shows the days that the person is away by Staff Manager, also to the supervisor who approves it. Only the days are shown, never the type or the reason. An absence is not hours and changes no total, and hours recorded on such a day are pointed out. When Staff Manager does not answer, or does not show the person's absences to you, the week says that they are not known.

## Upgrading

Take a backup first, as before every update. Then pull the new image and restart the container, or replace the application. No database changes. The new setting `SUITE_ABSENCES_URL` is optional; without it nothing changes.

Business Suite 0.22.0 uses this version. Update there the whole suite as its README tells; an older suite stays with version 0.4.

## Downloads

`timesheet-v0.5.0-<platform>.zip` packages for Linux (x64, Arm64), Windows (x64) and macOS (Apple silicon) include the .NET runtime; nothing else needs to be installed. Check them against `SHA256SUMS`. The container image is `ghcr.io/jsp-it/timesheet:0.5.0` (or `:0.5`).

See the [changelog](https://github.com/JSP-IT/timesheet/blob/main/CHANGELOG.md) for details.

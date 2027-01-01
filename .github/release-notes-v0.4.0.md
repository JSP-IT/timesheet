Timesheet 0.4.0 shows which approved hours have been invoiced and which have not, so that none are forgotten. Invoicing 0.2.0 tells it.

## Added

- **What has not been invoiced yet.** With the new setting `SUITE_INVOICED_TIME_URL`, administrators and supervisors have the page *Invoicing status*: the approved billable hours of a period, by project and by entry, and whether each is on a draft, on an issued invoice or not invoiced, with a link to the invoice and a CSV file. An entry that was corrected after it was invoiced is marked. When Invoicing does not answer or the person has no role there, the page says that it is not known what has been invoiced. Nothing of the answer is stored.
- `POST /api/suite/time-projects` lets Quotation Calculator open a project that it has just made in Project Management also in Timesheet, when the person is an administrator. The same project is opened only once.
- The address `/admin/projects?edit=<id>` opens the project for editing.

## Upgrading

Take a backup first, as before every update. Then pull the new image and restart the container, or replace the application. The new setting `SUITE_INVOICED_TIME_URL` is optional; without it nothing changes.

Business Suite 0.21.0 uses this version. Update there the whole suite as its README tells; an older suite stays with version 0.3.

## Downloads

`timesheet-v0.4.0-<platform>.zip` packages for Linux (x64, Arm64), Windows (x64) and macOS (Apple silicon) include the .NET runtime; nothing else needs to be installed. Check them against `SHA256SUMS`. The container image is `ghcr.io/jsp-it/timesheet:0.4.0` (or `:0.4`).

See the [changelog](https://github.com/JSP-IT/timesheet/blob/main/CHANGELOG.md) for details.

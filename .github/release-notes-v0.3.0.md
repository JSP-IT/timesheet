Timesheet 0.3.0 fits Business Suite 0.20.0: projects come from Project Management, customers from several apps, and approved hours go to Invoicing.

## Added

- **Projects from Project Management.** An administrator can link a project to one there, or take a new project from there, with the new setting `SUITE_PROJECTS_URL`. Timesheet keeps its own projects: entries, weeks and approvals do not change, one project there is linked to at most one here, and a link can be removed.
- **Customers from several apps.** `SUITE_DIRECTORY_URL` can have several addresses separated by commas. They are searched at the same time, the results are shown by app, and an app that does not answer does not hide the others.
- A page for customers, on which a customer that is already here can be linked to the same customer in another app. Its name and business ID stay as they are. The page is shown with single sign-on.
- `GET /api/suite/project-hours` gives Project Management the sums of recorded, approved and billable time of linked projects: of everybody for administrators, of their teams for supervisors, and of their own time for others.
- `GET /api/suite/billable-time` gives Invoicing the billable entries of approved weeks, for administrators and for supervisors of the teams they lead. A week that is reopened disappears from it at once.
- A file of chosen customers and projects for Mileage Tracker, with only names, codes and ids.

## Changed

- The export and import of Business Suite have the links of projects and customers. Documents from earlier versions can still be imported.

## Upgrading

Take a backup first, as before every update. Then pull the new image and restart the container, or replace the application. The database is updated by itself at the start. The new settings are optional; without them nothing changes.

Business Suite 0.20.0 uses this version. Update there the whole suite as its README tells; an older suite stays with version 0.2.

## Downloads

`timesheet-v0.3.0-<platform>.zip` packages for Linux (x64, Arm64), Windows (x64) and macOS (Apple silicon) include the .NET runtime; nothing else needs to be installed. Check them against `SHA256SUMS`. The container image is `ghcr.io/jsp-it/timesheet:0.3.0` (or `:0.3`).

See the [changelog](https://github.com/JSP-IT/timesheet/blob/main/CHANGELOG.md) for details.

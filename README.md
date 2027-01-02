# Timesheet

[![CI](https://github.com/JSP-IT/timesheet/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/JSP-IT/timesheet/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/JSP-IT/timesheet)](https://github.com/JSP-IT/timesheet/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)
![Blazor](https://img.shields.io/badge/Blazor-Server-512bd4)
![SQLite or PostgreSQL](https://img.shields.io/badge/SQLite%20or%20PostgreSQL-003b57)

> **Part of [Business Suite](https://github.com/JSP-IT/jsp-business-suite)** from its version 0.16.0: JSP-IT business apps as one self-hosted suite, with single sign-on, a shared dashboard and one Docker Compose setup. Timesheet also works on its own, as described below.

In the user interface the application is called *Timesheet*, and *Tuntikirjaus* in Finnish. A self-hosted application
for recording working time: people record their hours or run a timer, submit the week, and a supervisor approves it
and exports it as CSV or PDF. In Finnish and English, with SQLite or PostgreSQL. It works on its own or as part of
Business Suite. No paid services, external APIs or telemetry.

By JSP-IT Solutions.

![A person's week with the timer, the entry form and the entries of each day](docs/screenshots/week.png)

## Contents

- [Features](#features)
- [Quick start](#quick-start)
- [Operating Modes and Deployment Options](#operating-modes-and-deployment-options)
- [Integrations with other JSP-IT applications](#integrations-with-other-jsp-it-applications)
- [How a week works](#how-a-week-works)
- [Roles](#roles)
- [Time zones and daylight saving](#time-zones-and-daylight-saving)
- [Reports](#reports)
- [Configuration](#configuration)
- [Single sign-on](#single-sign-on)
- [Privacy](#privacy)
- [Backup and restore](#backup-and-restore)
- [Development](#development)
- [Licence](#licence)

## Features

- **Entries** with a start and an end, or only a duration, for a project or without one, billable or not.
- **Timer** that keeps running on the server when the browser is closed.
- **Checks:** entries of one person cannot overlap, a day cannot have more hours than it has, and time in the future
  is refused. The database refuses overlaps too.
- **Weekly approval:** submit, withdraw, approve, return for correction with a reason, and reopen. A submitted week is
  locked, and every step is kept with its time, person and hours.
- **Projects and customers** with a project code and a default for billable work.
- **Reports** of a week as CSV and PDF.
- **Audit log** of every change. It cannot be edited.
- **Data export** of everything stored about a person, for the person and for administrators.
- **Single sign-on** with OpenID Connect, next to local accounts or instead of them.
- **Isolated mode** without any outbound connections.
- Works on phones, and follows the device's light or dark theme.

| | |
| --- | --- |
| ![Weeks that wait for approval](docs/screenshots/approvals.png) | ![A submitted week with the buttons to approve or return it](docs/screenshots/approve.png) |
| **Approvals** | **Approving a week** |
| ![The same week in the dark theme](docs/screenshots/week-dark.png) | ![The audit log](docs/screenshots/audit.png) |
| **Dark theme** | **Audit log** (administrators) |
| <img src="docs/screenshots/week-phone.png" alt="The week on a phone" width="300"> | ![Approved hours by project, and which of them have been invoiced](docs/screenshots/invoiced-time.png) |
| **Phone** | **Invoicing status** (administrators, with Invoicing in the suite) |
| ![Projects, with a search for customers of other apps and for projects of Project Management](docs/screenshots/projects.png) | ![A week that tells on which days the person is away](docs/screenshots/week-absences.png) |
| **Projects** (administrators) | **Days away** in the week (with Staff Manager in the suite) |

<details>
<summary>Kuvat suomeksi (in Finnish)</summary>

| | |
| --- | --- |
| ![Oma viikko: ajastin, uusi kirjaus ja päivien kirjaukset](docs/screenshots/fi/week.png) | ![Lähetetty viikko, jonka voi hyväksyä tai palauttaa](docs/screenshots/fi/approve.png) |
| **Oma viikko** | **Viikon hyväksyminen** |
| ![Viikot, jotka odottavat hyväksyntää](docs/screenshots/fi/approvals.png) | ![Tapahtumaloki](docs/screenshots/fi/audit.png) |
| **Hyväksynnät** | **Tapahtumaloki** (ylläpitäjät) |
| ![Sama viikko tummalla teemalla](docs/screenshots/fi/week-dark.png) | <img src="docs/screenshots/fi/week-phone.png" alt="Viikko puhelimella" width="300"> |
| **Tumma teema** | **Puhelin** |
| ![Hyväksytyt tunnit projekteittain ja mitkä niistä on laskutettu](docs/screenshots/fi/invoiced-time.png) | ![Projektit sekä asiakkaan haku muista sovelluksista ja projektin haku Projektinhallinnasta](docs/screenshots/fi/projects.png) |
| **Laskutustilanne** (ylläpitäjät, kun sarjassa on Laskutus) | **Projektit** (ylläpitäjät) |
| ![Viikko kertoo, minä päivinä henkilö on poissa](docs/screenshots/fi/week-absences.png) | |
| **Poissaolopäivät** viikolla (kun sarjassa on Henkilöstö) | |

</details>

Timesheet records and approves time. It does not calculate pay, overtime or flexitime balances, and it does not
check that working hours follow the law or a collective agreement.

## Quick start

With Docker:

```bash
git clone https://github.com/JSP-IT/timesheet.git
cd timesheet
docker compose up -d
```

Open http://localhost:8080 on the same computer. The first visit asks you to create the administrator's account, so do that right away.
Then, under **Manage**:

1. **Users:** add the people, and give each approver the role *Supervisor*.
2. **Teams:** add a team, tick its members, and choose its approvers. Without a team, only an administrator can
   approve a person's weeks.
3. **Projects:** add the projects and their customers.
4. **Settings:** set the organisation's name and time zone.

With PostgreSQL instead of SQLite:

```bash
POSTGRES_PASSWORD=change-me docker compose -f compose.yaml -f compose.postgres.yaml up -d
```

### Ready-made image

Each [release](https://github.com/JSP-IT/timesheet/releases) has an image for `linux/amd64` and `linux/arm64`:
`ghcr.io/jsp-it/timesheet:<version>`, for example `0.5.0`, or `0.5` for the latest 0.5 release. To use it with the
Compose files instead of building one:

```bash
docker pull ghcr.io/jsp-it/timesheet:0.1
docker tag ghcr.io/jsp-it/timesheet:0.1 timesheet:local
docker compose up -d --no-build
```

### Without Docker

Each release also has packages for Linux (x64 and Arm64), Windows (x64) and macOS (Apple silicon) that include the .NET
runtime. Check the download against `SHA256SUMS`, unpack it and run in its folder:

```bash
./Timesheet --urls http://127.0.0.1:8080       # Windows: Timesheet.exe --urls http://127.0.0.1:8080
```

The database `timesheet.db` is created in the folder you start it from. Set `DataProtection__KeysPath` to a folder of its
own, so that people stay signed in over a restart.

### Sample data

In the same folder, this adds a fictitious company to an empty database:

```bash
SAMPLE_DATA=true DEFAULT_LANGUAGE=en docker compose up -d
```

The company is in the default language: `fi` or `en`.

Sign in as
`admin@example.com`, `supervisor@example.com` or `employee@example.com` with the password `sample-password`. The
password is public, so never use the sample data for real work.

## Operating Modes and Deployment Options

Timesheet works on its own, without Business Suite or any other service: one server with its own accounts,
and a browser for everyone. That is the default.

| Mode | Support | In this app |
| --- | --- | --- |
| Standalone | Supported | The default: accounts and passwords of its own, SQLite in the same container or folder. |
| Server | Supported | Always a server, with Docker, the ready-made image or a package for Linux, Windows or macOS. PostgreSQL is optional. |
| Local | Not applicable | Submitting and approving weeks happens between people, so the records are on a server and never only in one browser. |
| Offline | Not supported | The pages need a connection to the application's server all the time. The internet is not needed. |
| Isolated | Supported | `ISOLATED_MODE=true` stops every outbound connection. See [Isolated mode](#isolated-mode). |
| Headless | Not supported | Everything is done in the browser, and a command-line tool would save no step. A week can be exported as CSV or PDF. |
| Several organizations | Supported | One server for organizations that do not share anything, each with its own address, database and sign-in. Off by default. See [Several organizations on one server](#several-organizations-on-one-server). |
| Suite-integrated | Supported | Single sign-on, the dashboard's figures, day and notifications, and customers from other apps. Business Suite 0.16.0 or later. Projects and billable time need Business Suite 0.20.0, and the invoicing status a later one. |

| | |
| --- | --- |
| Needs a server | Yes, one of your own. A computer in the office network is enough. |
| Internet | Not needed in use, when the single sign-on provider is inside the organisation or not used |
| Local network | From the browsers to the server; with PostgreSQL, from the server to the database |
| Sign-in | Own accounts with passwords; [single sign-on](#single-sign-on) next to them or instead of them |
| Where the data is | In the server's SQLite file, or in PostgreSQL |
| Data this app owns | Time entries, weeks and their approvals, projects, teams, and its own list of customers |
| Synchronization | None. A customer or a project found in another app is copied once or only linked, and later changes in either app stay there. |
| Backup and restore | See [Backup and restore](#backup-and-restore) |

### Isolated mode

`ISOLATED_MODE=true` stops every outbound connection of the application, whatever the other settings say. People sign in
with local accounts, the suite features are off, and administrators see a badge and a notice. The settings that are
ignored are listed by name in the log at start. The database connection is not affected.

If no administrator has a password, because everyone has used single sign-on, the first-run setup page opens again. It
gives the person with that email address a password and the administrator's role. Since 0.2.0 it asks for a
code that is in the server's log and changes at every start:

```bash
docker compose logs app | grep "setup page"
```

Versions 0.1.0 and 0.1.1 do not ask for a code, so with them turn the mode on and set the password while nobody else can
reach the application.

### Several organizations on one server

An accounting office or a group of companies can serve several organizations from one server process. They share the
program and the port, and nothing else: each has its own address, database, accounts, sign-in, keys, settings and
background work. Without the setting `ORGANIZATIONS_PATH` nothing of this is in use, and an installation is for one
organization as always.

`ORGANIZATIONS_PATH` is a folder with a file for each organization. The name of the file, without `.json`, is the name of the
organization: letters `a`–`z`, numbers and hyphens. The file has the same settings as an installation for one
organization, for example `/organizations/acme.json`:

```json
{
  "PUBLIC_URL": "https://hours.acme.example",
  "OIDC_ISSUER": "https://auth.acme.example/realms/acme",
  "OIDC_CLIENT_SECRET_FILE": "/run/secrets/acme-oidc"
}
```

```bash
docker run -d --name timesheet -p 127.0.0.1:8080:8080 -v timesheet-data:/data -v ./organizations:/organizations:ro \
  -e ORGANIZATIONS_PATH=/organizations -e Security__SecureCookies=true -e Security__TrustedNetworks=172.16.0.0/12 timesheet:local
```

| Setting | Where | Meaning |
| --- | --- | --- |
| `ORGANIZATIONS_PATH` | Environment | The folder with the files. |
| `ORGANIZATIONS_DATA_PATH` | Environment | Where the data is, by default `/data`. Each organization has a folder there with its name: `timesheet.db` and `keys`. |
| `PUBLIC_URL` | File, required | The address of the organization. Its host chooses the organization, so every organization needs a host of its own. |
| `HOSTS` | File | More hosts that lead to the organization, separated by commas, such as a name that other apps use inside the network. |
| `Database:Provider`, `ConnectionStrings:Default` | File | `postgres` and a database of its own. Without them the organization has an SQLite file. |
| The settings of [single sign-on](#single-sign-on), the suite and the other apps | File only | The server does not start when one of them is in its environment, because it would concern everybody. |
| `ISOLATED_MODE` | Either | In the environment it concerns every organization, and then no file can have it. |

- The folder is read every five seconds. A new file starts an organization, a changed one starts it again, and a removed
  one stops it. The others go on. The data of a removed organization stays until you delete its folder or database.
- **The reverse proxy must pass on the host** that the person's browser asked for, and let in only the hosts that are in use.
  `X-Forwarded-Host` does not choose the organization.
- A file with an unknown setting, or with an address or a database that another organization already has, is not used: the log tells
  why, and the address answers 404. If such a mistake is made in the file of an organization that runs, it stops until the file is corrected.
- An organization that cannot start, for example because its database is away, answers 503 and is tried again every 30 seconds.
- An organization that is being stopped or started again answers 503 too. When its file has been taken away, 404 tells that it has
  stopped and nothing uses its database any more.
- `/health` at any other address tells about the process, and at the organization's address about that organization.
- Every organization makes its first administrator at its own address, so do that right away, or set `AUTH_LOCAL_LOGIN` to `false`.
- The organizations share the memory and the processor, are updated together, and all stop if the process stops. The
  files can have secrets: let only the server read them. When an organization must not depend on the others in this way, give
  it an installation of its own.

### When something is not available

- **The application's server**: the pages stop working until it answers. A timer that was running goes on, because the
  server counts from its start time.
- **The internet**: no effect on the application itself.
- **The single sign-on provider**: signing in through it is not possible. People who are signed in go on, and passwords
  work if they are on.
- **The suite's dashboard**: the bell and the administrators' messages are not shown. Everything else works.
- **An app whose customers or projects are searched**: the search says that it does not answer, and you can type the
  customer or the project. When customers are searched in several apps, the others are still shown.
- **Invoicing**: the page *Invoicing status* shows the approved billable hours and says that it is not known what has been
  invoiced. It never shows such hours as not invoiced.
- **Staff Manager**: the week says that the absences are not known. It never shows a person as being at work for that reason.
- **In isolated mode**: no single sign-on, no customer or project search, no invoicing status, no absences, no links and no suite features. Links that were
  made earlier are kept and are back when the mode is turned off. The dashboard shows Timesheet as
  not reachable.

### Examples

- **A small company on one computer**: `docker compose up -d` as in [Quick start](#quick-start). It listens only on that
  computer until you put a reverse proxy with HTTPS in front of it.
- **In the suite**: `OIDC_ISSUER`, `PUBLIC_URL`, `SUITE_URL` and `SUITE_DIRECTORY_URL`; the suite's Compose file sets
  them for you. `SUITE_PROJECTS_URL` is for Project Management, `SUITE_INVOICED_TIME_URL` for Invoicing and `SUITE_ABSENCES_URL` for
  Staff Manager.
- **Several companies on one server**: a file for each in the folder `ORGANIZATIONS_PATH`, as in
  [Several organizations on one server](#several-organizations-on-one-server).
- **In a closed network**: load the image from a file, tag it `timesheet:local`, and start with `ISOLATED_MODE=true docker compose up -d --no-build`.

How the modes work in the whole suite:
[operating modes](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/operating-modes.md).

## Integrations with other JSP-IT applications

Every integration is optional and off until its setting is given. They follow the suite's
[integration contract](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/integration.md). Projects, hours of a project,
billable time and the file for Mileage Tracker are in Timesheet 0.3.0 and later. The invoicing status and opening a project from
Quotation Calculator are in 0.4.0 and later. Absences on the week are in 0.5.0 and later.

| Application | Integration | Data exchanged | Requirements |
| --- | --- | --- | --- |
| Business Suite | Dashboard, from this app | The person's hours, weeks to submit or approve, the day, the agenda and notifications | Suite 0.16.0 or later, single sign-on |
| Business Suite | Example data, export and import, both ways | The organisation's records as one file, for administrators | The same |
| Business Suite | Bell and messages, to this app | What the dashboard shows in every app | `SUITE_URL` |
| Quotation Calculator | Customers, to this app | Name, business ID and a link | `SUITE_DIRECTORY_URL`, single sign-on, a role in Quotation Calculator |
| Contract Reminder | Partners, to this app | Name, business ID and a link | The same. Before 0.3.0 only one app at a time |
| [Customer Management](https://github.com/JSP-IT/customer-management) | Customers, to this app | Name, business ID and a link | The same |
| [Project Management](https://github.com/JSP-IT/project-management) | Projects, to this app | Name, code, customer, whether billable, and a link | `SUITE_PROJECTS_URL`, single sign-on, a role in Project Management |
| Project Management | Hours of a project, from this app | Only sums: recorded, approved and billable minutes, and the last day | A link to the project here, and `SUITE_HOURS_URL` in Project Management |
| [Invoicing](https://github.com/JSP-IT/invoicing) | Billable time, from this app | Approved billable entries: day, minutes, description, the person's name, project and customer | An administrator or a supervisor here, and `SUITE_BILLABLE_TIME_URL` in Invoicing |
| Invoicing | Invoiced time, to this app | Which entries are on a draft or an issued invoice, with the invoice's name and link. Nothing is stored here | `SUITE_INVOICED_TIME_URL`, single sign-on, a role in Invoicing |
| [Staff Manager](https://github.com/JSP-IT/staff-manager) | Absences on the week, to this app | The days of approved absences. Never the type or the reason. Nothing is stored here | Staff Manager 0.4.0 or later, `SUITE_ABSENCES_URL`, single sign-on, a role in Staff Manager |
| Quotation Calculator | A new project, to this app | The project's name and code, its customer's name and business ID, whether billable, and their ids | An administrator here, and `SUITE_TIME_PROJECT_URL` in Quotation Calculator |
| Mileage Tracker | Customers and projects, from this app as a file | Names, codes and ids of the chosen ones | Single sign-on here; Mileage Tracker 0.2.0 or later |

**Example of the dashboard**: a supervisor sees "Weeks to approve: 3" on the suite's start page and opens the list from it.

**Example of the customers**: an administrator adds a project for a customer who has had a quotation. They search the name
on the projects page and pick it, and the business ID comes with it.

**Example of Today**: a week that you have not submitted stays under *Overdue or waiting* on the dashboard until you
submit it, and a supervisor sees each week that waits for approval there, also on the days after it came.

**Example of the projects**: an administrator opens the project *Club house*
and links it to *P-2027-005 Club room renovation*. Its entries, weeks and approvals do not change, and Project Management
can now compare the planned hours with the recorded ones.

**Example of invoicing**: a supervisor opens *Invoicing status* from **Approvals** at the beginning of a month. The page shows
how many approved hours of each project are not on any invoice yet, so the missing ones are found before the next invoices.

**Example of a new project**: an administrator makes a project of an accepted quotation in Quotation Calculator and chooses to
open it in Timesheet too. Everyone can record hours on it at once.

**Example of the file**: under **Projects**, an administrator opens *Project reference file*, chooses the
projects and downloads the file for Mileage Tracker.

**Example of the absences**: a supervisor approves the weeks of the team. One week has no hours on Thursday and Friday, and it
tells that the person is away on those days, so there is no need to ask.

People and teams are kept separately here and in Staff Manager. Your own weeks that
have not been submitted are also in the agenda that Business Calendar and Meeting Minutes read,
when this app's address is in their `SUITE_AGENDA_URLS`.

### Business Suite

With [single sign-on](#single-sign-on), the application can be a part of
[Business Suite](https://github.com/JSP-IT/jsp-business-suite). [docs/api.md](docs/api.md) describes the endpoints.

| Variable | Meaning |
| --- | --- |
| `SUITE_URL` | The dashboard's address. Adds a link to it, the bell and the administrators' messages. |
| `SUITE_INTERNAL_URL` | The dashboard's address for calls from the server, when it is another one. |
| `SUITE_DIRECTORY_URL` | The address of Customer Management, Quotation Calculator or Contract Reminder for calls from the server. Its customers can then be searched for a project. Several addresses separated by commas: all are searched, and the results are shown by app in this order. |
| `SUITE_PROJECTS_URL` | The address of Project Management for calls from the server. Its projects can then be linked. |
| `SUITE_INVOICED_TIME_URL` | The address of Invoicing for calls from the server. Administrators and supervisors can then see which approved hours have been invoiced. |
| `SUITE_ABSENCES_URL` | The address of Staff Manager for calls from the server. The week then shows the days that the person is away. |

- **Sign-in and roles**: every call has the person's own access token, so the other app shows only what the person may
  see. Searching customers and projects needs the administrator's role here.
- **One language**: the application is in the language the person has chosen in the suite. The dashboard's link
  (`/auth/oidc/login?next=...&lang=fi`) decides the first page, and a page opened in another way follows the `language`
  of the suite bar: it is saved for the person and the page is loaded again once, unless the person has already typed
  something (then the next page is in the new language). FI/EN in the top bar changes the language here at once and
  tells the dashboard (`PUT /api/suite-bar/language`, at most 3 seconds), so that the other apps follow; if that fails,
  the session keeps its own language. An administrator who changes another person's language changes it only here.
- **Who owns the data**: Timesheet owns the hours and their approvals, and its own projects. The customer belongs to the
  app it was found in; here is only a copy of the name, the business ID and the link.
- **Links**: under **Projects**, a project is linked to one in Project Management, or a new one is taken
  from there. One project there is linked to at most one here. Under **Customers**, a customer that is already here is
  linked to the same customer in another app. Linking changes only the link: names, codes and business IDs stay, and
  recorded entries are never touched. A link can be removed, and the audit log has both.
- **Absences**: the week shows the days that the person is away, by the rights of the one who looks at it in Staff Manager:
  everyone sees their own, and there also those of their team and reports. A person is found there by the email address. An
  absence is not hours: it is not counted in any total, report or approval, and it does not prevent recording time. Hours on such
  a day are pointed out. When Staff Manager gives no whole answer, the week says that the absences are not known.
- **Invoicing status**: an administrator sees everybody's approved billable hours, and a supervisor those of the teams they lead,
  for at most 184 days at a time. An entry is *not invoiced* only when Invoicing gave a whole answer without it. Without an
  answer, without a role in Invoicing or when it has more entries than it can give, the page says that it is not known. An entry
  with a newer version than the invoiced one is marked as changed after invoicing. The entries do not change.
- **A project opened from Quotation Calculator** is linked to the one in Project Management, and opening it again gives the same
  project. Its customer is the one linked to the same record, or the only one with the same business ID when that is not
  linked elsewhere; otherwise a new one. A customer is never chosen by name alone, so a new one whose name is in use gets a number
  after it. A missing or used code is replaced with a free one.
- **Billing the same hours once** is Invoicing's responsibility. Timesheet gives each entry a permanent id and a version
  that grows when the entry changes, and gives only entries of weeks that are approved at that moment. It has no prices.
- **When the other side is away or isolated**: see [When something is not available](#when-something-is-not-available).

How the apps of the suite work together:
[app connections](https://github.com/JSP-IT/jsp-business-suite/blob/main/docs/app-connections.md).

## How a week works

| Status | Who can do what |
| --- | --- |
| **Open** | The person adds, changes and deletes entries, and submits the week. |
| **Submitted** | The entries are locked. The person can withdraw the week; an approver can approve or return it. |
| **Returned** | The person corrects the entries and submits again. The approver's reason is shown. |
| **Approved** | The entries are locked. An approver can reopen the week with a reason. |

An approver never changes another person's entries: they return the week and the person corrects it. Nobody decides on
their own week, not even an administrator. Weeks are ISO weeks, from Monday to Sunday.

## Roles

| Role | Can |
| --- | --- |
| **Employee** | Record time, submit weeks and export their own data. |
| **Supervisor** | Also see and decide on the weeks of the teams they are an approver of. |
| **Administrator** | Also see everyone's weeks, and manage users, teams, projects and settings, and read the audit log. |

Permissions are checked on the server from the current account for every action, so a role that was taken away stops
working at once, also in a page that is already open.

## Time zones and daylight saving

Times are stored in UTC together with the time zone they were entered in. Each person can have their own zone; the
others use the organisation's. An entry over midnight belongs to the day it starts on.

- When the clocks go back, an hour occurs twice. The form then asks which one is meant.
- When the clocks go forward, a time that does not exist is refused.
- Durations are real elapsed time: 00:00–08:00 is seven or nine hours on those nights.

## Reports

The week page has **CSV** and **PDF** links, also for an approver. The CSV is UTF-8; in Finnish it uses semicolons and
decimal commas, in English commas and points, as spreadsheets in those languages expect. Start and end times carry
their UTC offset. Texts that a spreadsheet would run as a formula are made harmless with a leading apostrophe.

## Configuration

`compose.yaml` reads these from the environment or an `.env` file:

| Variable | Default | Meaning |
| --- | --- | --- |
| `HTTP_PORT` | `8080` | The port on the host. |
| `HTTP_ADDRESS` | `127.0.0.1` | The address on the host. `0.0.0.0` opens the application to the network without encryption; prefer a reverse proxy. |
| `DEFAULT_LANGUAGE` | `fi` | `fi` or `en`, before a person has chosen. |
| `SECURE_COOKIES` | `false` | Set to `true` when the application is served over HTTPS. |
| `TRUSTED_PROXIES` | empty | IP addresses of reverse proxies whose forwarded headers are trusted, separated by commas. |
| `TRUSTED_NETWORKS` | empty | The same as networks, such as `172.16.0.0/12`, when the proxy's address changes. |
| `SAMPLE_DATA` | `false` | Adds the sample data to an empty database, in the default language. |
| `POSTGRES_PASSWORD` | – | Required with `compose.postgres.yaml`. |

Without Docker, the settings are those of [appsettings.json](src/Timesheet/appsettings.json); as environment
variables, `Security:SessionMinutes` is written `Security__SessionMinutes`.

Serve the application over HTTPS through a reverse proxy when it is used over a network.

## Single sign-on

The application signs people in through an OpenID Connect provider, such as Keycloak, with the authorization code flow
and PKCE. Local accounts keep working next to it unless they are turned off.

| Variable | Meaning |
| --- | --- |
| `OIDC_ISSUER` | The issuer, such as `https://auth.example.com/realms/example`. Turns single sign-on on. |
| `OIDC_CLIENT_ID` | The client id, by default `timesheet`. |
| `OIDC_CLIENT_SECRET` | The client secret, or `OIDC_CLIENT_SECRET_FILE` with the path of a file that has it. |
| `OIDC_PROVIDER_NAME` | The name on the sign-in button. |
| `PUBLIC_URL` | The application's own address, such as `https://timesheet.example.com`. Required. |
| `AUTH_LOCAL_LOGIN` | `false` turns off passwords and the first-run setup, and the sign-in page goes straight to the provider. |

At the provider, make a confidential client with the redirect address `<PUBLIC_URL>/auth/oidc/callback` and the
sign-out address `<PUBLIC_URL>/`. Give it the client roles `employee`, `supervisor` and `admin`, and see that the tokens
have them in `resource_access.timesheet.roles`.

- A person without any of the roles does not get in. With several, the most privileged one counts.
- The role is updated at every sign-in, and the audit log records a change.
- An existing account is linked by its email address, only if the provider has verified the address.
- Teams, and who approves for them, are managed in the application.
- Signing out elsewhere ends the application's session too: OpenID Connect Back-Channel Logout. Set the client's
  back-channel logout URL at the provider to `/auth/oidc/backchannel-logout` at an address of the application that the
  provider reaches, for example `http://timesheet:8080/auth/oidc/backchannel-logout`, and have the session id (`sid`) sent
  with it. When the person signs out, or an administrator ends their session at the provider, the application refuses the
  cookies of that session at once, and a page that is open ends within a minute. Other browsers and password sessions go
  on. The application remembers an ended session for at least 30 days and at least as long as its cookies live. If it does not answer
  when the provider calls, its session lasts until it expires. Without single sign-on the address answers 404.

## Privacy

The application stores names, email addresses, working times, descriptions and the audit log. It does not store IP
addresses, and passwords are stored only as hashes.

- A person downloads their own data under **My account**; an administrator can export it for them under **Users**, which
  the audit log records.
- Closing an account ends its sessions and keeps the records.
- A sign-in through single sign-on stores the provider's identifier of the person. After a sign-out at the provider the
  application keeps the identifier of the ended session, or of the person, for at least 30 days. The provider's tokens stay in the
  server's memory until the person signs out.
- **There is no automatic deletion yet.** Decide how long you keep the records, and check what the law requires of
  working-time records in your country.

## Backup and restore

With SQLite, the volume `data` holds the database and the keys that protect the sign-in cookies:

```bash
docker compose stop
docker compose cp app:/data ./backup
docker compose start
```

To restore, copy the files back to the stopped container with `docker compose cp ./backup/. app:/data`. With
PostgreSQL, back the database up with `pg_dump`.

With [several organizations](#several-organizations-on-one-server), the folder `/data/<name>` has the database and the keys of one
organization. To restore only one, take its file out of the folder of the organizations, wait until its address answers 404 and the log says it
has stopped, copy its data back and return the file. The folder of the files needs a backup too.

## Development

See [CONTRIBUTING.md](CONTRIBUTING.md). The application is ASP.NET Core and Blazor on .NET 10:

- `src/Timesheet.Core`: weeks, durations, time zones and intervals, without other dependencies
- `src/Timesheet/Work`: the rules and permissions
- `src/Timesheet/Hosting`: several organizations in one process
- `src/Timesheet/Suite`: single sign-on, isolated mode and the suite endpoints
- `src/Timesheet/Data`: the database, its migrations and the constraints that also hold outside the application
- `src/Timesheet/Components`: the pages

Report security problems as described in [SECURITY.md](SECURITY.md).

## Licence

[MIT](LICENSE). The licences of the dependencies are in [docs/dependency-licenses.md](docs/dependency-licenses.md).

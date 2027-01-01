# Suite endpoints

Timesheet offers the endpoints of the Business Suite integration contract, version 1, under `/api/suite/`.
They exist only when [single sign-on](../README.md#single-sign-on) is on and answer 404 otherwise, also in
[isolated mode](../README.md#isolated-mode).

## Requests

- **Authentication:** `Authorization: Bearer <access token>`, an access token of the single sign-on provider. The
  issuer, the signature, the lifetime and the audience (the app's client id) are checked. The role comes from the
  token, and a person without an account gets one, as at the first sign-in.
- **Language:** `Accept-Language` with `fi` or `en`.
- **Caching:** every answer has `Cache-Control: no-store`.

| Endpoint | Role | Purpose |
| --- | --- | --- |
| `GET /api/suite/summary` | any | Numbers for the dashboard |
| `GET /api/suite/feed` | any | What began to wait for the person on a day, and what others did |
| `GET /api/suite/agenda` | any | What waits for the person, over a period |
| `GET /api/suite/notifications` | any | What needs the person's attention |
| `GET /api/suite/project-hours` | any | Sums of the time of linked projects, for Project Management |
| `GET /api/suite/billable-time` | supervisor, admin | Approved billable entries, for Invoicing |
| `POST /api/suite/time-projects` | admin | Opens a project of Project Management here, for Quotation Calculator |
| `GET /api/suite/demo` | any | Whether there is example data |
| `POST /api/suite/demo`, `DELETE /api/suite/demo` | admin | Adds or removes example data |
| `GET /api/suite/export` | admin | Everything the organisation has in the app |
| `GET /api/suite/import`, `POST /api/suite/import` | admin | Whether an import is possible; the import |

The provider of single sign-on also calls `POST /auth/oidc/backchannel-logout` with a signed `logout_token` in a form
(OpenID Connect Back-Channel Logout 1.0), when a person signs out there. It answers an empty `200`, also when the app has
no such session; `400` with `{"error": "invalid_request"}`; `503` with `{"error": "unavailable"}` when the provider's
keys cannot be fetched; and `404` without single sign-on.

## Errors

An error is a problem document (`application/problem+json`) with a stable `error` and a translated `message`:

| Status | `error` | When |
| --- | --- | --- |
| 400 | `validation` | A parameter is not valid. |
| 401 | `unauthorized`, `invalid_token` | The token is missing or not valid. |
| 403 | `forbidden` | No role in this app, a closed account, or the endpoint needs a higher role. |
| 413 | `too_large` | The import is larger than 64 MB, or another request than 64 kB. |
| 503 | `unavailable` | The keys of the single sign-on provider cannot be read. |

A refused import answers plain JSON, as described [below](#export-and-import).

## Summary

```json
{
  "contract": 1,
  "app": "timesheet",
  "items": [
    { "id": "hours_this_week", "label": "Hours this week", "value": 22, "tone": "neutral", "url": "https://timesheet.example.com/" },
    { "id": "weeks_to_submit", "label": "Weeks to submit", "value": 1, "tone": "warning", "url": "https://timesheet.example.com/week/2027-W05" },
    { "id": "weeks_to_approve", "label": "Weeks to approve", "value": 3, "tone": "warning", "url": "https://timesheet.example.com/approvals" }
  ]
}
```

- `hours_this_week`: full hours, rounded down.
- `weeks_to_submit`: the person's weeks before this one that have entries and are not submitted, from the last 26
  weeks, and every week that was returned to them. The link opens the oldest.
- `weeks_to_approve`: only for supervisors and administrators, the weeks that they may decide on.

## Feed and agenda

`GET /api/suite/feed?date=2027-02-10&tz=Europe/Helsinki`. Both parameters are optional: today, and the person's own
time zone. `GET /api/suite/agenda?from=2027-02-01&to=2027-02-28&tz=Europe/Helsinki` needs a period of at most 92 days.

| Item | `kind` | `id` | Day and `tone` |
| --- | --- | --- | --- |
| The person's own week that has not been submitted | `agenda` | `submit:2027-w05` | The Monday after the week, or the day it was returned. `warning` on that day and `danger` after it. |
| A week that waits for the person's approval | `agenda` | `approve:12:2027-w05` | The day it was submitted, `warning` |
| A decision of someone else on the person's own week, or a week that was submitted and no longer waits | `activity` | `step:31` | When it happened. An approval is `good`. |

- **The same weeks as in the summary.** The first two are the weeks that `weeks_to_submit` and `weeks_to_approve` count,
  and an item disappears when the week is submitted or decided on.
- **`scope=all`** in the agenda adds the weeks to approve. Without it the agenda has only the person's own weeks, for a
  personal calendar. Another value is the same as none. The feed always has both.
- **`mine`** is `true` for the person's own weeks and for the weeks that wait for their approval.
- What the person did themselves is left out. The feed has at most 50 items, and the agenda 500, the nearest to today.

## Notifications

`GET /api/suite/notifications?since=2027-01-11T00:00:00Z`. `since` is an RFC 3339 time; without it, the last 30 days.
At most 100 items, the newest first.

| Kind | `id` | `time` |
| --- | --- | --- |
| `week_to_submit` | `submit:2027-w05` | The end of the week in the person's time zone |
| `week_returned` | `returned:2027-w05` | When it was returned or reopened |
| `week_approved` | `approved:2027-w05` | When it was approved |
| `week_to_approve` (supervisors and administrators) | `approve:12:2027-w05` | When it was submitted |

A notification disappears when it no longer applies. The same week needing attention again has the same `id` and a
later `time`.

## Links to other apps

From version 0.3.0. A project can be linked to a project of Project Management, and a customer to a customer of
Customer Management, Quotation Calculator or Contract Reminder. The endpoints below use these ids:

| Record | `app` and `id` when it is linked | Otherwise |
| --- | --- | --- |
| Project | `project-management`, `project:5` | `timesheet`, `timesheet-project:12` |
| Customer | `customer-management`, `customer:12`, or the id in the app it was found in | `timesheet`, `timesheet-customer:7` |
| Entry | | `entry:<uid>`, which never changes, also not in an export and import |

A customer that was found in another app with version 0.2.0 or earlier has no id until it is found or linked again, so
it goes by Timesheet's own id. `name`, `code` and `businessId` are those in Timesheet; a missing one is an empty string.

## Hours of a project

`GET /api/suite/project-hours?ids=project:5,project:6`, with 1 to 50 ids of Project Management. Only sums, never entries or
people:

```json
{
  "contract": 1,
  "app": "timesheet",
  "scope": "all",
  "items": [
    { "project": "project:5", "minutes": 5430, "approvedMinutes": 4800, "billableMinutes": 5100, "lastDate": "2027-01-29" }
  ]
}
```

- `scope` tells whose time is in the sums: `all` for administrators, `team` for a supervisor who leads a team, themselves
  included, and `own` for everyone else.
- A project that is not linked is left out. A linked one without hours has zeros and `lastDate` `null`.
- `approvedMinutes` counts weeks that are approved now. A running timer is not counted.

## Billable time

`GET /api/suite/billable-time?from=2027-01-01&to=2027-01-31&project=project:5&customer=customer:12` gives the billable
entries of weeks that are approved now. Administrators get everybody's and supervisors those of the active teams they lead;
others get 403.

```json
{
  "contract": 1,
  "app": "timesheet",
  "name": "Timesheet",
  "more": false,
  "items": [
    {
      "id": "entry:9b0c1b1e-3d55-4a57-9a35-2f6a6a4f1f10",
      "version": 3,
      "date": "2027-01-11",
      "minutes": 450,
      "person": "Aino Example",
      "description": "Painting",
      "project": { "id": "project:5", "app": "project-management", "code": "P-2027-005", "name": "Club room renovation" },
      "customer": { "id": "customer:12", "app": "customer-management", "name": "Asunto Oy Koivurinne", "businessId": "1234567-8" }
    }
  ]
}
```

- `from` and `to` are required, both included, at most 366 days. `project` and `customer` are optional.
- `ids` with 1 to 50 entry ids gives those entries, and the other parameters are then not used. An entry that is gone, is not
  approved any more or is not for this person is left out without telling which.
- At most 1000 entries, by day. `more` tells that there were more: ask for a shorter period.
- `version` grows whenever the entry changes. A week must be reopened for that, and the entry is not given before the week is
  approved again.
- `customer` is `null` for work without a customer.
- **`customer=customer:12` means Customer Management's customer 12.** Quotation Calculator has ids of the same form, so its
  customers are not found with this parameter; they are in the answer without it, with `app` `quotation-calculator`.
- Nothing else is given of the person or the day: no address, times of day, notes or prices.

### What has been invoiced

Timesheet asks it from Invoicing, at the address in `SUITE_INVOICED_TIME_URL`, when an administrator or a supervisor opens the page
*Invoicing status*: `GET /api/suite/invoiced-time?from=2027-02-01&to=2027-02-28` with the person's own token.

- Whole weeks are asked for. An entry that was corrected after it was invoiced may now be on another day of its week, and Invoicing
  knows it by the earlier day.
- An entry is shown as not invoiced only when the answer is whole. An error, `more` `true`, or one entry that does not
  follow the contract makes everything *not known*. Only the title and the link of an invoice may be missing.
- Nothing of the answer is stored.

### Which days a person is away

Timesheet asks it from Staff Manager, at the address in `SUITE_ABSENCES_URL`, when a week is opened:
`GET /api/suite/absences?from=2027-02-08&to=2027-02-14` with the token of the one who looks at the week. For another person's week
it has `&email=`, the address of the person here.

- Only the days and the link are read. The absences are shown and never counted, and nothing of the answer is stored.
- An error, a wrong week, or one absence that does not follow the contract makes the absences *not known*. So does `person`
  `null`: Staff Manager does not know the person, or the one who asks does not see the absences there.

## Opening a project

`POST /api/suite/time-projects`, for administrators:

```json
{
  "project": { "app": "project-management", "id": "project:5", "code": "P-2027-005", "name": "Club room renovation", "url": "https://projects.example.com/projects/5" },
  "customer": { "app": "customer-management", "id": "customer:12", "name": "Asunto Oy Koivurinne", "businessId": "1234567-8", "url": "https://customers.example.com/customers/12" },
  "billable": true
}
```

The answer is 201 for a new project, and 200 with the one that is already linked to the same project, which does not change:

```json
{
  "contract": 1,
  "app": "timesheet",
  "name": "Timesheet",
  "project": { "id": "timesheet-project:8", "title": "Club room renovation", "url": "https://timesheet.example.com/admin/projects?edit=8" }
}
```

- `project.app`, which is always `project-management`, `project.id` and `project.name` are required. `code` has at most 30
  characters. Without a code, or when it is in use, the project gets a free one, such as `P-2027-005-2` or `TS-1`.
- `customer` is optional. When it is given, its `app`, `id` and `name` are required.
- The customer is the one that is linked to the same record. Otherwise it is the only one with the same business ID, when it is not
  linked to another record: it gets the link, and its name and business ID stay. Otherwise a new one is made. When its name is
  in use, it gets a number after it, such as `Asunto Oy Koivurinne (2)`.
- `url` of the project and of the customer are optional. They are the links that the pages here show. An address that is not `http` or
  `https`, or has more than 500 characters, is left out.
- `billable` tells whether new entries are billable by default. Without it they are not.
- Other fields are not read. Two requests at the same moment make one project.

## Project reference file

Under **Projects**, *Project reference file* gives an administrator a file `project-references.json` for Mileage Tracker, of
the format `business-suite/project-references`, version 1. It is shown with single sign-on.

```json
{
  "format": "business-suite/project-references",
  "version": 1,
  "app": "timesheet",
  "exportedAt": "2027-01-29T12:00:00Z",
  "customers": [ { "app": "customer-management", "id": "customer:12", "name": "Asunto Oy Koivurinne" } ],
  "projects": [
    { "app": "timesheet", "id": "timesheet-project:12", "code": "WEB", "name": "Website", "customer": { "app": "customer-management", "id": "customer:12" } }
  ]
}
```

- UTF-8, at most 2 MB, 5000 customers and 5000 projects. The customer of a chosen project is in the file too.
- Closed projects and customers and example data cannot be chosen.
- The audit log tells who made a file and how many records it had.

## Example data

`POST /api/suite/demo?tz=Europe/Helsinki` adds a team of three fictitious people with projects and three weeks of time,
in the language of the request, and replaces an earlier set. `DELETE` removes it. Only marked rows are removed. The
example people cannot sign in, and real people cannot record time on example projects.

Everyone with the role supervisor leads the example team, so that they have weeks to approve. After a new supervisor has
signed in for the first time, add the example data again.

## Export and import

`GET /api/suite/export` answers a document of the format `timesheet-suite-export`, version 1:

| Part | Contents |
| --- | --- |
| `users` | `ref`, `email`, `name`, `active` and `prefs` (`locale`, `timeZone`) |
| `data.settings` | `organizationName`, `timeZone` |
| `data.teams` | With `members`: `user` (a `ref`) and `lead` |
| `data.customers`, `data.projects` | As on the projects page, with the links to other apps: `sourceApp`, `sourceId`, `sourceTitle` and `sourceUrl`, and the customer's `sourceName`. The ids and titles, and the links of projects, are from version 0.3.0; a document without them is still imported. |
| `data.entries` | `date`, `start` and `end` in UTC or null, `minutes`, `timeZone`, `projectId`, `description`, `billable` |
| `data.weeks` | `monday`, `status` and the approval `steps` |
| `data.audit` | The audit log, except the exports, imports and example data of this installation |

Passwords, sessions, single sign-on subjects, roles and example data are never in it. **The document contains personal
data:** keep it encrypted and delete it when it is no longer needed. Every export and import is in the audit log.

`POST /api/suite/import` takes `{"contract": 1, "exportId": "...", "document": {...}, "urlRewrites": [...]}` into an app
without teams, customers, projects, entries or weeks. Example data does not count and is removed. The whole document is
checked first, and nothing is written if anything is wrong.

- People are matched by email address. New ones get the role *Employee* and no password; their role comes at the first
  sign-in.
- Records keep their ids. People do not, and the audit log is changed to match.
- `urlRewrites` apply to the links of customers and projects to other apps.

| Status | `error` | When |
| --- | --- | --- |
| 400 | `unsupported_format` | Another format, or a newer version. |
| 400 | `invalid_document` | `detail` tells what is wrong, in English. |
| 409 | `not_empty` | `blocking` has the number of records of each kind. |

# Changelog

All notable changes to this project are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.2.0] - 2026-12-26

### Security

- **Signing out of Business Suite signs out here too.** Before, the app stayed signed in until its own session
  expired, so on a shared computer the next person got in. Now the sign-in service tells the app when a person signs out
  in the suite or in another app of it, or when an administrator ends their sessions there. The sessions of that browser end at
  once, and a page that is open within a minute. Other browsers, and sessions that started with a password, go on. The
  client at the sign-in service needs the new back-channel logout address; see the README.
- In isolated mode, the setup page that gives an administrator a password now asks for a code when there are people in
  the application already. The code is in the server's log and changes at every start. Earlier anyone who could reach
  the application could use the page while no administrator had a password. The first setup of an empty application
  needs no code.

### Added

- The dashboard's Today keeps showing your weeks that you have not submitted, and the weeks that wait for your approval,
  until they are done. Earlier a week to approve was there only on the day it was sent. The weeks are the same that the
  numbers on the dashboard count, and Today can show only your own matters.
- Your own weeks that have not been submitted are in your calendar subscription from the dashboard.

### Changed

- The link back to Business Suite is now the first thing in the header at every width. It always says
  **Business Suite**, the name the suite and its apps now use for it everywhere. On a phone it is on a row of its own
  above the app's name.
- The app calls itself **Timesheet**, and **Tuntikirjaus** in Finnish, without the *JSP-* in front. In Finnish the other
  apps of Business Suite also have their Finnish names everywhere, for example where a customer was found.
- The menus go behind one menu button before they would no longer fit, and a long name is cut in the header.
- The README tells which operating modes there are, what happens when something is not available, and what is exchanged
  with the other apps of the suite.

### Fixed

- **The app follows the language chosen in Business Suite**, and the suite follows the language chosen in the app. An
  app opened from the suite's dashboard shows its first page in the language of the dashboard, a page opened from a
  bookmark changes to it, and FI/EN here changes the language of the whole suite. The choice is saved for you.
  A page on which you have already typed something is not loaded again: the next page is in the new language.

## [0.1.1] - 2026-12-26

### Security

- A sign-in link whose return address had a tab after the first slash could send the person to another site after signing in, because browsers leave the tab out. Return addresses with control characters now lead to the start page.

### Changed

- The example data that JSP-IT Business Suite adds is now that of the example company the suite's apps share: the
  people, the customers and the work are the same as in the other apps, and the people have addresses like theirs.
- Supervisors lead the example team of the suite, so that they can try approving weeks.
- The sample data is in the default language: Finnish or English.

## [0.1.0] - 2026-12-25

First release.

### Added

- Time entries with times or a duration, a timer, projects, customers and billable work.
- Weekly approval: submit, withdraw, approve, return and reopen.
- CSV and PDF reports of a week.
- Users, teams, projects, settings and an audit log.
- Export of a person's data.
- Single sign-on with OpenID Connect, next to local accounts or instead of them.
- The JSP-IT Business Suite endpoints: summary, feed, notifications, example data, export and import; the suite bar, and
  customers from another app of the suite.
- Isolated mode without outbound connections.
- Finnish and English, SQLite and PostgreSQL, a Docker image and sample data.

[Unreleased]: https://github.com/JSP-IT/timesheet/compare/v0.2.0...HEAD
[0.2.0]: https://github.com/JSP-IT/timesheet/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/JSP-IT/timesheet/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/JSP-IT/timesheet/releases/tag/v0.1.0

Timesheet 0.2.0 fits Business Suite 0.19.0: one language and one sign-out in the whole suite, the same link back in every header, and a more complete **Today** on the dashboard. Without the suite the app works as before.

## Security

- **Signing out of Business Suite signs out here too.** Before, the app stayed signed in until its own session expired, so on a shared computer the next person got in. Now the sign-in service tells the app when a person signs out in the suite or in another app of it, or when an administrator ends their sessions there. The sessions of that browser end at once, and a page that is open within a minute. Other browsers, and sessions that started with a password, go on. The client at the sign-in service needs the new back-channel logout address; see the README.
- In isolated mode, the setup page that gives an administrator a password now asks for a code when there are people in the application already. The code is in the server's log and changes at every start. Earlier anyone who could reach the application could use the page while no administrator had a password. The first setup of an empty application needs no code.

## Added

- The dashboard's Today keeps showing your weeks that you have not submitted, and the weeks that wait for your approval, until they are done. Earlier a week to approve was there only on the day it was sent. The weeks are the same that the numbers on the dashboard count, and Today can show only your own matters.
- Your own weeks that have not been submitted are in your calendar subscription from the dashboard.

## Changed

- The link back to Business Suite is now the first thing in the header at every width. It always says **Business Suite**, the name the suite and its apps now use for it everywhere. On a phone it is on a row of its own above the app's name.
- The app calls itself **Timesheet**, and **Tuntikirjaus** in Finnish, without the *JSP-* in front. In Finnish the other apps of Business Suite also have their Finnish names everywhere, for example where a customer was found.
- The menus go behind one menu button before they would no longer fit, and a long name is cut in the header.
- The README tells which operating modes there are, what happens when something is not available, and what is exchanged with the other apps of the suite.

## Fixed

- **The app follows the language chosen in Business Suite**, and the suite follows the language chosen in the app. An app opened from the suite's dashboard shows its first page in the language of the dashboard, a page opened from a bookmark changes to it, and FI/EN here changes the language of the whole suite. The choice is saved for you. A page on which you have already typed something is not loaded again: the next page is in the new language.

## Upgrading

Take a backup first, as before every update. Then pull the new image and restart the container, or replace the application. The database is updated by itself at the start. There are no new settings.

Business Suite 0.19.0 uses this version. Update there the whole suite and run its `upgrade.sh`, which makes signing out reach every app; an older suite stays with version 0.1.

## Downloads

`timesheet-v0.2.0-<platform>.zip` packages for Linux (x64, Arm64), Windows (x64) and macOS (Apple silicon) include the .NET runtime; nothing else needs to be installed. Check them against `SHA256SUMS`. The container image is `ghcr.io/jsp-it/timesheet:0.2.0` (or `:0.2`).

See the [changelog](https://github.com/JSP-IT/timesheet/blob/main/CHANGELOG.md) for details.

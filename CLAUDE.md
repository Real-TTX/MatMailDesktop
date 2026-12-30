# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code.

## What this is

**MatMail for Windows, macOS and Linux**: the calendar, lists, meals, recipes and board of a [MatMail](https://github.com/Real-TTX/MatMail) server in a native window. It has no data of its own.
The name people see is **MatMail**; "Desktop" appears only in About and in the name of the repository. Bundle `info.schmoldt.matmail.desktop`, device client `matmail-desktop`, accent `#b0506e`.

Stack: .NET 10, C#, **Avalonia 11.3** without XAML, with **MatDesktop** (`src/MatMailDesktop/MatDesktop` and `src/MatMailDesktop.Core/MatDesktop`, copies from MatDesign: never edit), SkiaSharp 2.88.
The interface is `/api/apps/v1` (MatMail: `docs/APP-API.md`); a change of it begins there. In MatCloud (`FamilyHost.Cloud`) the same calls are at `/api/v1/family` and the sign-in is
MatCloud's own; `FamilyClient` is the only place that knows the difference. `LiveTests` take both (`MATMAIL_HOST=cloud`).

## Build, run, test

- **Build:** `dotnet build src/MatMailDesktop`. Expected: 0 warnings. On Windows the framework is `net10.0-windows…`, elsewhere `net10.0` (`DesktopTargetFramework`).
- **Run:** `dotnet run --project src/MatMailDesktop`, with `MATMAIL_DATA_DIR=<folder>` beside an installed MatMail.
- **Tests:** `dotnet test tests/MatMailDesktop.Tests --blame-hang-timeout 3m`. They run against `FakeFamily`, a small MatMail in memory; its day is 2026-12-29.
  - `WindowTests` opens every page in German and English, wide and narrow, and fails for a cut-off button or a word that does not fit. `MATMAIL_SHOTS=<folder>` keeps a picture of every page,
    `MATMAIL_SHOTS_THEME=dark` dark ones: look at them after a change of a page. The pictures of the README (`docs/images`) come from there.
  - `LiveTests` do everything the program can do against a real TEST MatMail (`MATMAIL_SERVER`, `MATMAIL_TOKEN`, `MATMAIL_OTHER_TOKEN`; tokens from `scripts/test-token.mjs <url> matmail-desktop`
    of MatMail). Run them after every change of the interface: the fake only answers what we think a server says.
- **Setup:** `scripts/check-setup.ps1 <MatMailSetup.exe>` installs and removes for real: only in the CI.

## Map

```
src/MatMailDesktop.Core    no window
  Business/        MatMailApp (what one running program shares, connect, disconnect), Family (the questions and changes, the connection, live), Reminders, Updates, Installation, Autostart, LinuxApp, LauncherLink
  Server/          FamilyClient (the requests, the sign-in of a device, the line for changes)
  Models/          Records (the answers and what forms send), Rule (a series), AppSettings
  Infrastructure/  AppPaths, KeptAnswers (every answer as a file for the next start and for the time without a server), TokenStore, JsonFile, FileLog
src/MatMailDesktop
  Program, App (one instance, setup, end), MainWindow (menu, circles, which page), TrayIcon (reminders), Updater, Words (days and times as words), Ui (short ways to a control)
  Controls/        People, Fields (dates, series, pictures), Rows (events, tasks, posts as rows), Panels (CardGrid, SideBySide, FittingLines), MonthGrid, PhotoView
  Pages/           one file per area; Page is the base (asking, saving, errors at their field)
```

## Rules

- **Pages ask `Family`, never `FamilyClient`** and know nothing of HTTP. `Page` shows the kept answer first and the new one when it comes (`ShowAsync`).
- **The server decides who may do what.** `CanEdit`, `IsAdmin`, `CanDelete` hide the buttons; a refusal comes with a sentence that is shown as it is, at its field if it names one.
- **Days are `DateOnly`, times `TimeOnly`**, never a moment: an event at 17:00 stays there in every zone. An unknown part of a series is shown and not changed.
- **A list page and a page of its own to edit**, no inline editing. Footer of a form: `MatPage.FormActions(save, back, delete)`. Only a comment, a new entry of a list and checking off happen in place.
- **The title bar is 68 px**, from MatDesktop. The ways through weeks and months stand in the toolbar below the title, or a narrow window has no room for the title.
- **Colours** only from MatDesktop (`Use(...)`), except those of members and lists, which come from the server. Something on or off is a `Chip`, never a bare `ToggleButton`.
- **Texts** as pairs `T("Deutsch", "English")`, `F(...)` with values; the words of the web app. One short sentence that says what to do.
- **The token** lies in `TokenStore` only (DPAPI, keychain, keyring), never in the settings, a log or an argument.
- **Notifications** only for what the person did not cause: reminders, posts of others.
- **Git**: commit under the user's name only, never a Claude/Anthropic co-author trailer or a "generated with" line. A push to `main` publishes, `dev` only builds.

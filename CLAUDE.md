# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code.

## What this is

**MatMail for Windows, macOS and Linux**: a calm mail client for a [MatMail](https://github.com/Real-TTX/MatMail) server, for mailboxes at a provider (IMAP and SMTP), and for an archive on this device. ThixMail, the Outlook-like client of ThixOffice, is another program: no ribbon and no calendar here.
The name people see is **MatMail**; "Desktop" appears only in About and in the name of the repository. Bundle `info.schmoldt.matmail.desktop`, device client `matmail-desktop`, app id in MatCloud `matmail`, accent `#475569`.

Stack: .NET 10, C#, **Avalonia 11.3** without XAML, **MatDesktop** (`src/MatMailDesktop/MatDesktop` and `src/MatMailDesktop.Core/MatDesktop`, copies from MatDesign: never edit), MailKit, HtmlSanitizer, SQLite with FTS5, SkiaSharp 2.88.
The server speaks `/api/apps/v1` (MatMail: `docs/APP-API.md`); a change of it begins there. The archive, the records in MatCloud and the outbox are described in `docs/FORMAT.md`: MatMailMobile reads and writes the same, so change it in both.

## Build, run, test

- **Build:** `dotnet build MatMailDesktop.slnx`. Expected: 0 warnings. On Windows the framework is `net10.0-windows…`, elsewhere `net10.0` (`DesktopTargetFramework`).
- **Run:** `dotnet run --project src/MatMailDesktop -- --data-dir <folder>`: beside an installed MatMail. There are no environment variables, and there will be none.
- **Tests**, one run at a time on one computer: `dotnet test tests/MatMailDesktop.Core.Tests` (no window) and `dotnet test tests/MatMailDesktop.Tests` (every window without a screen), each with `--blame-hang-timeout 1m`.
  - The small servers of the tests (`FakeServer`, `FakeImap`, `FakeCloud`) are in memory. `LiveTests` do the same against real trial servers, named in `tests/local.json` (`tests/README.md`): run them after every change of what goes over the line, the fakes only answer what we think a server says. Never a real mailbox.
  - `WindowTests` fail for a cut-off button or a word that does not fit. `"shots"` in `tests/local.json` keeps a picture of every page, `"theme": "dark"` dark ones: look at them after a change of a page. The view of a message is a native browser and stays empty there: look at it in the program.
- **Setup:** `scripts/check-setup.ps1 <MatMailSetup.exe>` installs and removes for real: only in the CI.
- A push to `main` publishes, `dev` only builds and tests.

## Map

```
src/MatMailDesktop.Core    no window
  Business/        MatMailApp (what one running program shares; .Actions: everything a person does), SourceRunner (one per account: rounds, operations, letters), Updates, Installation, Autostart, LinuxApp, LauncherLink
  Sources/         MailSource (what a source can do), ServerSource + ServerClient (MatMail), ImapSource + ImapLink, ArchiveSource (.eml files), AutoConfig + DnsLookup (the servers of an address)
  Store/           MailStore (one SQLite file: folders, messages, records, letters, operations), SearchText (the language of the search), SearchFilter (the fields of the search panel as its text and back)
  Cloud/           CloudSync (accounts, signatures, templates, saved searches)
  Reading/         MailRenderer (a message as safe HTML, its attachments)
  Writing/         Writer (new, answer, forward, mailto), LetterBuilder, MimeText, SafeHtml
  Models/          the records of all this, AppSettings
  Infrastructure/  AppPaths, Secrets, JsonFile, FileLog
src/MatMailDesktop
  Program, App (one instance, setup, end), Shell (what the windows share), MainWindow (menu, search, keys), TrayIcon, Updater, Words, Ui
  Mail/            MailPage (list and what is done with it), ConversationRow, PickArea (the check box of a row), MailDrag (on the way to a folder of the menu), ReaderView (the open conversation, or what can be done with several)
  Writing/         ComposeWindow, PeopleField
  Browser/         IBrowser with WebView2, WKWebView and WebKitGTK; LocalPages (the pages they load), MessagePage, EditorPage, Look (colours)
  Pages/, Dialogs/ one file per area; Page is the base (saving, errors at their field)
  Web/             styles and the script of the editor
```

## Rules

- **The store is what the windows show.** A change goes into the store at once and into the line of operations; `SourceRunner` carries it to the source. Windows never ask a source for a list.
- **A letter goes out once.** `clientId` is made with the letter and stays. The states are in `docs/FORMAT.md`; what is unclear is said, never sent again by itself.
- **A password goes only to servers a person has confirmed on this device**: one that came from MatCloud or was changed asks again, and so does another certificate. Without encryption only on this computer.
- **Mail is hostile.** A browser without scripts shows it, from a place of its own with a strict policy (`LocalPages`, `MessagePage.Policy`). Nothing comes from the internet before the person says so; links open in the browser of the system. New HTML goes through `MailRenderer` or `SafeHtml`.
- **The pages in the browser follow the look of MatMail**, not that of the system: colours from `Look`, never `prefers-color-scheme`.
- **Keys** lie in `Secrets` only (DPAPI, keychain, keyring), never in the settings, a log, an argument or a record of MatCloud. Texts and subjects of mail are not logged either.
- **MatCloud takes two computers with the same name for one**: the later sign-in ends the earlier one. Tests give each its own `DeviceName`.
- **A list page and a page of its own to edit**, no inline editing. Footer of a form: `MatPage.FormActions(save, back, delete)`.
- **The title bar is 68 px**, from MatDesktop, never an own size. Colours only from MatDesktop (`Use(...)`), except the circles of people.
- **Texts** as pairs `T("Deutsch", "English")`, `F(...)` with values, with "du". One short sentence that says what to do.
- **A click in the list counts when the button goes up** (`MailPage.OnPressed`): a drag opens nothing and marks nothing as read. `IsChoosing` tells several that are being chosen from one that is open.
- **The store has a version** (`MailStore.Schema`): a change of its tables comes with the step from the version before, and a test that nothing is lost.
- **Notifications** only for new mail in an inbox.
- **Git**: commit under the user's name only, never a Claude/Anthropic co-author trailer or a "generated with" line.

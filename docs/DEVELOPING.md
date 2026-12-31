# How MatMail Desktop is built

.NET 10, C#, Avalonia 11.3 without XAML, MatDesktop (copies from MatDesign), MailKit, HtmlSanitizer, SQLite with FTS5. The server speaks `/api/apps/v1` (MatMail: `docs/APP-API.md`). What the archive, the records in MatCloud and the outbox look like is [FORMAT.md](FORMAT.md); MatMailMobile reads and writes the same.

## Where things are

```
src/MatMailDesktop.Core    no window
  Business/        MatMailApp (what one running program shares; .Actions: everything a person does), SourceRunner (one per account: rounds, operations, letters), Updates, Installation, Autostart
  Sources/         MailSource (what a source can do), ServerSource + ServerClient (MatMail), ImapSource + ImapLink, ArchiveSource (.eml files), AutoConfig + DnsLookup (the servers of an address)
  Store/           MailStore (one SQLite file: folders, messages, records, letters, operations), SearchText (the language of the search)
  Cloud/           CloudSync (accounts, signatures, templates, saved searches)
  Reading/         MailRenderer (a message as safe HTML, its attachments)
  Writing/         Writer (new, answer, forward, mailto), LetterBuilder, MimeText, SafeHtml
src/MatMailDesktop
  App, Shell (what the windows share), MainWindow (menu, search, keys), TrayIcon, Updater, Words, Ui
  Mail/            MailPage (list and what is done with it), ConversationRow, ReaderView (the open conversation)
  Writing/         ComposeWindow, PeopleField
  Browser/         IBrowser with WebView2, WKWebView and WebKitGTK; LocalPages (the pages they load), MessagePage, EditorPage
  Pages/, Dialogs/ one file per area
```

## How it works

- **The store is what the windows show.** A change goes into the store at once and into the line of operations; `SourceRunner` carries it to the source. Windows never ask a source.
- **A letter goes out once.** `clientId` is made with the letter and stays. What is unclear is said, never sent again by itself.
- **A password goes only to servers a person has confirmed on this device.** One that came from MatCloud or was changed asks again, and so does another certificate. Without encryption only on this computer.
- **Mail is hostile.** A browser without scripts shows it, from a place of its own with a strict policy (`LocalPages`, `MessagePage.Policy`). Nothing comes from the internet before the person says so. New HTML goes through `MailRenderer` or `SafeHtml`.
- **Keys** lie in `Secrets` only (DPAPI, keychain, keyring), never in the settings, a log, an argument or a record of MatCloud. Texts and subjects are not logged.
- **A fresh IMAP mailbox** often has an inbox only: MatMail makes Sent, Drafts, Trash and Archive there.
- **MatCloud takes two computers with the same name for one**: the later sign-in ends the earlier one.

## Tests

See [tests/README.md](../tests/README.md). One run at a time. The view of a message is a native browser and stays empty in the headless tests: look at it in the program (`--data-dir <folder>` runs it beside an installed one). A push to `main` publishes, `dev` only builds and tests.

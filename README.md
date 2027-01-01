# MatMail for Windows, macOS and Linux

A calm, modern mail client. All your inboxes in one list, conversations, a fast search, and everything still there without a connection.

![All inboxes](docs/images/inbox.png)

MatMail takes mail from where you have it:

- **A [MatMail](https://github.com/Real-TTX/MatMail) server.** You sign in in the browser; every company of your account comes along.
- **A mailbox at a provider**, straight by IMAP and SMTP: your own domain, GMX, web.de, iCloud, Gmail with an app password.
- **This device.** An archive of plain `.eml` files in a folder, without any server.

With **MatCloud** your accounts (never their passwords), signatures, templates and saved searches are the same on every device.

## What it does

- One inbox over all accounts, or each on its own; starred, drafts, sent, saved searches.
- Conversations with answer, forward, archive, move, star, spam and delete, and a way back.
- Search over everything, also offline, with a panel for sender, subject, attachment, size and period, or typed: `from:anna filename:pdf larger:5M is:unread after:2026-01-01`.
- Choose several conversations with their check boxes and archive, move, star or delete them at once, or drag them to a folder.
- Writing with formatting, pictures, attachments, signatures and templates; send later; a few seconds to take a letter back.
- What you do without a connection happens later. A letter goes out once, also when the line breaks or the computer restarts in between.
- Messages cannot run scripts, pictures from the internet load only when you say so, and links open in your browser.
- Notifications for new mail, light and dark, German and English, keys for everything (`F1`).

Passwords and keys lie in the protected storage of the system (DPAPI, keychain, keyring).

## State

[Download](https://github.com/Real-TTX/MatMailDesktop/releases/tag/release-channel): `MatMailSetup.exe` for Windows, `.dmg` for macOS, `.tar.gz` for Linux. Installed versions update themselves. Not in it yet: sign-in with Google or Microsoft (Outlook.com and Microsoft 365 no longer take a password), printing, encryption of messages (S/MIME, PGP).

## Building

.NET 10 SDK.

```
dotnet build MatMailDesktop.slnx
dotnet run --project src/MatMailDesktop -- --data-dir C:/Temp/matmail
dotnet test tests/MatMailDesktop.Core.Tests
dotnet test tests/MatMailDesktop.Tests
```

Linux needs WebKitGTK (`libwebkit2gtk-4.1-0`), Windows the WebView2 runtime that comes with it. More: [tests/README.md](tests/README.md) and [docs/FORMAT.md](docs/FORMAT.md) (the archive and the records in MatCloud, shared with the phone app).

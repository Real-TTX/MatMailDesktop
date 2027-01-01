# The MatMail format

What MatMail for the desktop and MatMail for the phone share: the archive on a device, the records in MatCloud and the rules of the outbox.
The mail of a MatMail server has a contract of its own (MatMail: `docs/APP-API.md`).

JSON is UTF-8 without a byte order mark, camelCase; moments are ISO 8601 in UTC (`2026-12-30T22:15:04Z`); enums are the texts below. **Unknown properties are kept**
when a client writes a record it read. A record with a `formatVersion` above the one a client knows is shown as far as possible and never written.

Version: **1**.

## 1. The archive ("Auf diesem Gerät")

An archive is a folder: on the computer wherever the person wants it (also on a NAS or in a cloud folder), on the phone in the documents of the app.

```
matmail-archive.json                                        what this folder is
Projekte/                                                   a folder of the archive
Projekte/Haus/2026-12-09 143200 Angebot Becker 3fa91c07.eml     a message
.matmail/state/3f/3fa91c07…e2.json                          read, starred (only when it is not the default)
.matmail/trash/2026-12-09 143200 Angebot Becker 3fa91c07.eml    a deleted message
```

### `matmail-archive.json`

`{ "format": "matmail-archive", "formatVersion": 1, "id": "<32 hex>", "name": "Archiv", "createdAt": "…" }`

A folder without this file is not an archive yet; opening it writes the file and changes nothing else. `.eml` files that are there already are messages of it.

### Folders

Folders are folders, at any depth. The path relative to the archive, with `/`, is the identity of a folder. Messages lie in every folder, the top one included (shown under the
name of the archive). A folder whose name begins with a dot is not shown. Links to other folders are not followed.

### Messages

- One message is one `.eml` file: **the bytes of the message as they came** (RFC 5322, from IMAP or `messages/{id}/raw`). A client never changes them, no header is added.
- The **identity** is the SHA-256 of the bytes, 64 lower-case hexadecimal digits, never the name of the file.
- The name is `yyyy-MM-dd HHmmss <subject> <first 8 digits of the SHA-256>.eml`. The time is that of the `Date` header in UTC, without one the time it was filed. Only the time of
  filing chooses the name; a person or another program may rename the file, and every `*.eml` (any case) is read.
- A name is made safe for every system: Unicode NFC; `/ \ : * ? " < > |` and control characters become `_`; runs of blanks become one; no blank or dot at either end;
  the subject has at most 80 characters and is `Ohne Betreff` when nothing is left. `CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9` get a `_` behind them.
  Folder names follow the same rule. Names that differ only in case are the same name.
- **Writing:** into `<name>.tmp` in the same folder, flushed, then renamed to its name. `*.tmp` is not read; one that is older than a day may be removed.
- **Filing twice:** a message whose SHA-256 is in the folder already is not written again. In two folders it is two files with one state.
- **Moving** renames the file. A message goes from an account into the archive in this order: write, read back and compare the SHA-256, only then delete it at the account.

### State

`.matmail/state/<first two digits>/<sha256>.json`: `{ "formatVersion": 1, "isRead": true, "isStarred": false, "updatedAt": "…" }`

Without the file a message is **read and not starred**. The later `updatedAt` wins. Written like a message (`.tmp`, rename). Losing the folder `.matmail` loses no message.

### Deleting

A deleted message moves to `.matmail/trash/`, and its state gets `"trashedFrom": "Projekte/Haus"` (`""` = the top folder). Restoring moves it back and removes the property; when the
folder is gone it is made again. Emptying the trash removes files for good; only the person does that. The state goes with the last file of a message.

### Several devices

There is no lock and no index in the archive. Every client keeps an index of its own as a cache and compares it with the folder (path, size, time of change) when it opens, when it is told
of a change, and now and then. A file that is gone is gone for the index as well.

## 2. MatCloud, stage A

App id **`matmail`** (`mail` belongs to ThixMail and is never read or written). The records lie in the general sync of MatCloud (MatCloud `docs/CONTRACT.md`, "The general sync"):

| Collection | Key | What |
| --- | --- | --- |
| `accounts` | the id of the account | a provider account without its password, or a MatMail server without its key |
| `signatures` | the id | a signature |
| `templates` | the id | a template |
| `views` | the id | a saved search |

`data` is the record as compact JSON, at most 2,000,000 characters. `contentHash` is the SHA-256 of `data` as UTF-8, lower-case hexadecimal. `updatedAt` of the item is the time of the
person's change. A deletion is a deleted item (tombstone). Other collections are left alone.

**Never in MatCloud:** passwords, app passwords, OAuth tokens, `mdk_` keys, accepted certificates, mail, addresses from mail, the outbox, the place of an archive.
An archive belongs to its device and is no record.

**Order of a round:** read all changes, then send. After signing in everything is read from revision 0 before anything is sent; what exists only here goes up then.
The last writer wins per record; a push that lost takes `current`. When the cloud knows less than the client has read (`latest` below the last revision), everything is read again.
Signing out leaves the records on the device.

Every record has `formatVersion` (1), `id` and `updatedAt` (the same moment as the item).

### `accounts`

```json
{
  "formatVersion": 1, "id": "9b1f…", "updatedAt": "…",
  "kind": "imap",
  "name": "Privat", "order": 1, "color": "#475569",
  "address": "anna@example.com", "senderName": "Anna Berger",
  "imap": { "host": "imap.example.com", "port": 993, "security": "tls", "user": "anna@example.com" },
  "smtp": { "host": "smtp.example.com", "port": 587, "security": "startTls", "user": "anna@example.com", "sameLogin": true },
  "signIn": "password", "provider": null,
  "serverSavesSent": false,
  "folders": { "sent": null, "drafts": null, "trash": null, "junk": null, "archive": null },
  "newSignatureId": null, "replySignatureId": null
}
```

- `kind`: `imap` (straight at the provider) or `server` (a MatMail server). Another kind is kept and not shown.
- `security`: `tls` (from the first byte), `startTls` (refused when the server does not offer it), `none` (only accepted for `localhost`, `127.0.0.1` and `::1`).
- `sameLogin`: SMTP takes the password of IMAP. `signIn`: `password` or `oauth`; `provider` is then `google` or `microsoft`.
- `serverSavesSent`: the provider puts what SMTP sends into *Sent* itself. `folders`: paths the person chose; null = by special use, then by name.
- `name` empty = the address is shown. `color` null = the client chooses.

A MatMail server is one record **per company**:

```json
{
  "formatVersion": 1, "id": "51d0…", "updatedAt": "…", "kind": "server",
  "name": "Muster GmbH", "order": 0, "color": null, "address": "anna@muster.example", "senderName": "Anna Berger",
  "server": { "url": "https://mail.muster.example", "companyId": 3, "companyName": "Muster GmbH", "userId": 12 }
}
```

`url` has the scheme and the host in lower case, a port only when it is not the usual one, the path of the installation if there is one, and no `/` at the end. The signatures and drafts of a MatMail server stay on it.

**The id** of an account is made once, when it is added, so two devices that add the same one write the same record:
the first 32 digits of the SHA-256 (lower-case hexadecimal, of the UTF-8 text) of

- `imap|<imap host in lower case>|<imap user in lower case>`
- `server|<url>|<userId>|<companyId>`

It stays when the settings change later.

**On another device** an account appears with "Anmelden" and stays idle until the person signs in there. When a record that came from the cloud changes `imap`, `smtp`, `signIn`, `provider` or
`server.url`, this device sends no password and no key there until the person has confirmed the new server here: a change in the cloud must not be able to lead a password to another host.

### `signatures`

`{ "formatVersion": 1, "id": "<32 hex>", "updatedAt": "…", "name": "Geschäftlich", "html": "<p>…</p>", "text": "…" }`

`html` is a fragment of the elements in "HTML of texts" below, `text` the same as plain text. Which signature an account uses stands in the account.

### `templates`

```json
{ "formatVersion": 1, "id": "…", "updatedAt": "…", "name": "Zusage", "subject": "Ihr Termin", "html": "<p>…</p>", "text": "…",
  "to": [ { "name": "Anna Berger", "address": "anna@example.com" } ], "cc": [] }
```

Attachments of a template stay on the device and are not in the record.

### `views`

`{ "formatVersion": 1, "id": "…", "updatedAt": "…", "name": "Rechnungen", "order": 0, "icon": "star", "query": "has:attachment subject:rechnung", "accounts": [] }`

`query` is the search language of section 3. `accounts` holds account ids; empty = all sources. `icon` is one of `search`, `star`, `mail`, `tag`, `folder`, `user`, `clock`; another one is shown as `search`.

### HTML of texts

Signatures and templates, and what the editors write: `p br div span b strong i em u s a ul ol li blockquote pre h1 h2 h3 img`, with the attributes `href` (http, https, mailto),
`src` (only `data:image/png`, `jpeg`, `gif`), `alt`, `width`, `height` and `style` with `color`, `background-color`, `font-weight`, `font-style`, `text-decoration`, `text-align`.
Everything else is dropped when it is read, whoever wrote it.

## 3. The search language

That of MatMail's web client (MatMail `Messaging/MailQuery.cs`), the same in every source. Terms next to each other all have to match.

| Term | Meaning |
| --- | --- |
| `word`, `"a phrase"` | in the subject, sender, recipients, text or the name of an attachment; upper and lower case are the same |
| `from:`/`von:`, `to:`/`an:` (with Cc), `subject:`/`betreff:` | in that field |
| `filename:`/`datei:`, `dateiname:`, `anhang:` | the name of an attachment contains it: `filename:pdf`, `filename:"angebot 2026"`, `filename:(a OR b)`, `-filename:ics` |
| `has:attachment`/`hat:anhang` | with an attachment |
| `is:`/`ist:` `unread read starred answered draft` / `ungelesen gelesen markiert beantwortet entwurf` | state |
| `in:`/`ordner:` `inbox sent drafts archive trash spam anywhere`, or the name or path of a folder | place; without it everything but the trash and spam |
| `before:`/`vor:`, `after:`/`nach:` with `yyyy-mm-dd` or `dd.mm.yyyy`; `older_than:`, `newer_than:`/`neuer_als:` with `7d 2w 3m 1y` | time of arrival |
| `larger:`/`größer:`, `smaller:`/`kleiner:` with `500k 5M` | size |
| `-term`, `a OR b` (`a \| b`), `( … )`, `{a b}` (either), `from:(anna OR ben)` | not, either, groups |

An unknown operator is a plain word. Clients write the English operators into a view.

### The names of attachments

- **Server:** a message of `changes` and of the lists has `attachmentNames`, an array of texts. An older server leaves it out: what a client knows stays. `GET sync/state` has `hasAttachmentNames: true` once the server knows the names of its old messages too. A client that sees this for the first time forgets its folder cursors of the account **once** (the texts it keeps stay), so the names arrive; it remembers that it did.
- **IMAP** and the **archive:** the names come from the message (`BODYSTRUCTURE`, the `.eml` file). What was read before a client knew names is asked for once more.

### The search panel

Its fields are written as text of this language and read back from it (`SearchFilter`, the web client's `mail-search.js`): `from: to: subject: filename:`, the words, `-without`, `in: newer_than: after: before: larger: smaller:` (in `M`), `has:attachment is:unread is:starred`.
Words with `OR` go into brackets when a field is set as well. A text with `OR` or brackets outside an operator stays one text, and so does everything no field has a place for.

## 4. The outbox

The outbox belongs to its device and is not shared. Both clients follow the same rules, so that **a message never goes out twice**, not even after a crash.

- Every message gets a `clientId` of 32 hexadecimal digits when writing begins. Each try uses the same one. Written on after a try, it gets a new one.
- The message is stored completely, attachments included, before the window closes.
- States: `waiting` (until `sendAt`, if it is set) → `sending` (stored **before** the first byte goes out) → gone, or `failed` (refused, with the reason) or `unclear`.

**MatMail server:** `key` = `clientId`. After a lost answer or a crash the same message is simply sent again; the server finds it in *Sent*.

**Straight at the provider:** the message is built once and kept as bytes, with `Message-ID: <clientId@domain of the sender>`. SMTP has no such protection, so:

1. An error **before** the end of `DATA` was sent: nothing went out; back to `waiting`.
2. A refusal of the server (4xx: later again, 5xx: `failed`).
3. The connection or the program ended **after** the end of `DATA` was sent, or the state is `sending` at the start of the program: look for the `Message-ID` in *Sent*. Found: it is gone.
   Not found: `unclear`. An unclear message is never sent by itself; the person decides ("Noch einmal senden" / "Als gesendet ablegen").
4. After a success the message is filed in *Sent* unless `serverSavesSent`; a retry of the filing looks for the `Message-ID` first.

**Send later** waits on the device: at `sendAt` the app has to run. It goes out at the next chance after that. The app says so where the time is chosen.

## 5. Changes to this format

Within version 1 only new properties, collections and icons are added. A change that an older client would get wrong raises `formatVersion` of that record. Both apps change this
file first.

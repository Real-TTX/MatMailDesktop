# Tests

- `MatMailDesktop.Core.Tests`: store, sources, search, sending, sync, against small servers in memory (`FakeServer`, `FakeImap`, `FakeCloud`).
- `MatMailDesktop.Tests`: every window without a screen, in German and English, wide and narrow.

One run at a time on one computer.

## `tests/local.json`

Git leaves it alone; nothing of it is needed. It says where pictures of the pages go and names trial servers for `LiveTests`. **Never a real mailbox.**

```json
{
  "shots": "C:/Temp/matmail", "theme": "dark",
  "server": { "url": "http://test-host:9933", "user": "admin@example.com", "password": "…" },
  "mail": { "url": "test-host", "user": "anna@example.com", "password": "…", "imap": 3993, "smtp": 3465 },
  "cloud": { "url": "http://localhost:4950", "user": "anna", "password": "…" }
}
```

A MatMail in a container with its database in memory, and GreenMail (`greenmail/standalone`) as the mail server, are enough.

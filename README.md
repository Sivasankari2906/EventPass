# EventPass – Event Ticketing with QR Check-in

Individual student project by **Sivasankari A (727723EUIT233)**, SKCET IT, Wipro COE .NET track. Domain: Hospitality & Services.

**Problem.** Many events still use paper tickets or screenshots. These are easy to copy, so one ticket can get
people in twice. Checking them by hand makes long queues at the door, and selling without a hard limit can sell
more tickets than there are seats.

**Solution.** EventPass sells a fixed number of tickets per ticket type. Each ticket gets its own QR code with a
random id. Door staff scan the QR code with a phone or laptop camera (or type the id), and the server marks the ticket
as used, so each ticket works once.

## 1. Features by role

**Organiser**
- Register, then create, edit, publish and unpublish events (local time and time zone, stored as UTC).
- Add ticket types with name, price, capacity and sales window. Capacity cannot drop below the tickets already sold.
- Create door-staff accounts, and disable or enable them.
- Report per event: sold, refunded, checked in, remaining, attendee list (first name only), CSV download, refund button.

**Attendee**
- Search published events by name or venue and open an event page with remaining tickets and sale state.
- Choose quantities; the total updates live (Ajax) and the page also works without JavaScript.
- Pay with a **simulated** payment ("Pay (demo)", no card data). 1 to 10 tickets per order.
- "My tickets": each ticket with its QR code and status (Valid, Checked in, Refunded); refund before the event starts.

**Door staff** (and the organiser)
- `/scan` page: pick an event (only events of the linked organiser, from 6 hours before start to the end),
  scan with the camera or type the ticket id. Result: OK, ALREADY USED, WRONG EVENT, REFUNDED, INVALID, EVENT ENDED or
  NOT STARTED, with a "Checked in X of Y" counter.

| Home | Event page | Order confirmed |
|---|---|---|
| ![Home](docs/screenshots/home.png) | ![Event detail](docs/screenshots/event-detail.png) | ![Checkout](docs/screenshots/checkout.png) |

| My tickets | Organiser: my events | Organiser: report | Door scanner |
|---|---|---|---|
| ![My tickets](docs/screenshots/my-tickets.png) | ![Organiser events](docs/screenshots/organiser-events.png) | ![Organiser report](docs/screenshots/organiser-report.png) | ![Scan](docs/screenshots/scan.png) |

## 2. How it works

```
 Browser (Razor pages, Bootstrap, checkout.js, scan.js + html5-qrcode)
    |  cookie login (pages)            |  Bearer JWT (scanner API only)
    v                                  v
 EventPass.Web  (ASP.NET Core MVC: controllers, filters, security headers, rate limiter, /api/*)
    |
    v
 EventPass.Core (TicketingService, CatalogService, OrderQueryService, QrService, EF Core DbContext)
    |
    v
 SQLite file (WAL mode), schema from EF Core migrations
```

**Rule 1: the last ticket cannot be sold twice.** Reserving is one SQL statement:
`UPDATE TicketTypes SET Sold = Sold + qty WHERE Id = @t AND Capacity - Sold >= qty` (plus: sales window open, event
published and not ended). If two buyers race for the last ticket, the database runs the updates one after the other;
the second one finds no capacity left, changes 0 rows and gets "sold out". A check constraint `Sold >= 0 AND Sold <= Capacity`
backs it up. All lines of one checkout run in one transaction, so an order is all or nothing.
A test runs 20 parallel buyers for 5 tickets: exactly 5 succeed.

**Rule 2: a ticket scans once.** Check-in is one statement:
`UPDATE Tickets SET Status = CheckedIn ... WHERE PublicId = @id AND EventId = @gate AND Status = Valid AND CheckedInAt IS NULL`
(plus the time window). 1 row changed means OK; 0 rows means a second read explains why (already used, wrong event,
refunded, ...). A test runs 20 parallel scans of one ticket: exactly 1 OK.

**QR design.** The QR code holds only the ticket's public id: 16 random bytes from `RandomNumberGenerator`
(128 bits), written as 22 Base64Url characters (`PublicIdGenerator.cs`). It carries no name, price or signature; the
server looks the id up in the database. Ids of the wrong shape are rejected before any database query. The QR PNG is
made by QRCoder and is only served to the buyer and to the event's organiser.

**Scanner flow (JWT).** Door staff log in with a normal cookie. The `/scan` page calls `POST /scan/token`
(cookie + antiforgery token) and gets a 10-minute HS256 JWT (issuer `EventPass`, audience `EventPass.Scan`).
`scan.js` sends each scan to `POST /api/checkin` with `Authorization: Bearer <token>`. That endpoint accepts only the
Bearer token (cookies are ignored, so it cannot be triggered by cross-site requests), checks signature, issuer,
audience and lifetime, re-reads the account on every call (still exists, not disabled, same role) and checks that
the door staff belongs to the event's organiser.

## 3. Tech stack

| Name | Version | Licence | Used for |
|---|---|---|---|
| .NET SDK / ASP.NET Core (net11.0) | SDK 11.0.101, runtime 11.0.1 | MIT | Web app, MVC, Identity, rate limiter |
| Microsoft.AspNetCore.Identity.EntityFrameworkCore | 11.0.1 | MIT | Accounts, password hashing, lockout, roles |
| Microsoft.EntityFrameworkCore.Sqlite | 11.0.1 | MIT | Data access |
| SQLite (native, via SQLitePCLRaw 3.0.5, Apache-2.0) | 3.53.4 | Public domain | Database |
| Microsoft.EntityFrameworkCore.Design + dotnet-ef tool | 11.0.1 | MIT | Migrations (design time only) |
| Microsoft.AspNetCore.Authentication.JwtBearer | 11.0.1 | MIT | Scanner API tokens |
| Microsoft.Bcl.Cryptography | 11.0.1 | MIT | Pinned to clear a NuGet audit warning (NU1903) |
| QRCoder | 1.9.0 | MIT | QR code PNGs |
| Bootstrap (vendored) | 5.3.8 | MIT | Layout and styles |
| html5-qrcode (vendored) | 2.3.9 | Apache-2.0 | Camera QR scanning in the browser |
| xunit / xunit.runner.visualstudio | 2.9.3 / 3.1.5 | Apache-2.0 | Tests |
| Microsoft.NET.Test.Sdk, Microsoft.AspNetCore.Mvc.Testing, coverlet.collector | 17.14.1, 11.0.1, 6.0.4 | MIT | Test runner, in-memory web server, coverage |

Licences come from each package's `.nuspec` or the vendored LICENSE file (build reports of stages 1, 2A, 2B, 2C).
Nothing in the stack is paid or closed source. **SQLite replaces SQL Server** and **a simulated payment replaces a
real payment gateway**, both on purpose, so the project runs on a laptop with no licence and no external account.
`dotnet list EventPass.sln package --vulnerable --include-transitive` reported no vulnerable packages (stage 2C).

## 4. Prerequisites and how to run

**.NET SDK.** `global.json` asks for SDK `11.0.101` (`rollForward: latestFeature`). It was installed on macOS
(Apple Silicon) with Homebrew:

```bash
brew install dotnet
export DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec   # as the Homebrew formula says
dotnet --version                                      # 11.0.101
```

Other ways (the official installer, `brew install --cask dotnet-sdk`, Windows, Linux) are not verified here; the
cask failed on this machine because its installer needs `sudo`.

**Environment variables** (the `__` maps to `:` in ASP.NET Core configuration; `dotnet user-secrets` in
`src/EventPass.Web` also works for the `EventPass:*` keys):

| Variable | What it does |
|---|---|
| `EventPass__SeedPassword` | Development only: password of the three demo accounts. Must meet the policy (12+ chars, upper, lower, digit, symbol). Unset = no demo accounts. Never logged. |
| `EventPass__JwtKey` | Signing key of the scanner JWT, at least 32 bytes. Required outside Development (the app refuses to start without it). Development without it: a random key per start. |
| `EventPass__DbPath` | Path of the SQLite file. Default: `eventpass.db` next to the app's binaries. |
| `EventPass__AutoMigrate` | `true` = create/upgrade the database on start outside Development. Development always migrates. Unset in Production = no table is created and the log says what to do. |
| `EventPass__BehindProxy` | `true` = trust `X-Forwarded-For` / `X-Forwarded-Proto` (needed behind a reverse proxy for HTTPS detection and per-IP limits). |
| `EventPass__KnownProxies` | Comma-separated IPs allowed to send those headers (default: loopback only). |
| `EventPass__RateLimit__RegisterPerMinute` | Register attempts per IP per minute (default 5). Login (`LoginPerMinute`, 10) and check-in (`CheckInPerMinute`, 120) have the same kind of setting. |
| `AllowedHosts` | Host names the app answers. Default `localhost;127.0.0.1` (`appsettings.json`), `*` in Development. |

**Demo accounts** (created only in Development when `EventPass__SeedPassword` is set; all use that password):
`organiser@eventpass.test`, `attendee@eventpass.test`, `door@eventpass.test` (door staff of the organiser).
A published "Demo Concert" and an unpublished "Draft Workshop" are seeded too.

**Build, test and run.** Start the app **from the Web project folder**: `appsettings.json` is read from the current
directory, so starting it from elsewhere loses `AllowedHosts` and the logging settings.

```bash
cd EventPass
dotnet build EventPass.sln
dotnet test EventPass.sln

cd src/EventPass.Web
export EventPass__SeedPassword='<your own strong password>'
dotnet run                      # Development profile, http://localhost:5148
```

Open http://localhost:5148 and log in with a demo account. `GET /health` returns `{"status":"ok"}`.

**Production-style start** (still from `src/EventPass.Web`):

```bash
export ASPNETCORE_ENVIRONMENT=Production ASPNETCORE_URLS=http://127.0.0.1:5199
export EventPass__JwtKey="$(openssl rand -base64 48)" EventPass__DbPath=/path/to/eventpass.db
export EventPass__AutoMigrate=true     # first start only
dotnet run --no-launch-profile
```

Checked: `/health` 200, `Host: evil.test` 400, the database got migration `20261217074355_InitialCreate` in WAL mode;
without `EventPass__JwtKey` the process exits (code 134) with "EventPass:JwtKey is not set".

## 5. Testing

```bash
dotnet test EventPass.sln                                    # 149 tests
dotnet test EventPass.sln --collect:"XPlat Code Coverage" --results-directory ./TestResults   # Cobertura XML
RUNS=3 scripts/test-all.sh     # Release build once, then the suite RUNS times (default 3) to catch flaky tests
scripts/e2e-demo.sh            # real server on 127.0.0.1:5288, temp DB, curl with cookie jars, random secrets
```

Result in a clean copy: **149 passed, 0 failed**. Coverage (Cobertura line rate): **97.4% lines overall**
(EventPass.Core 97.5%, EventPass.Web 97.3%), **84.2% branches**. `test-all.sh` (1 run) and `e2e-demo.sh` both exited 0.

What the tests cover (xUnit, temporary SQLite file per test class, `WebApplicationFactory` for HTTP):
- Concurrency: 20 parallel buyers for 5 tickets, 20 parallel scans, 20 parallel checkouts, parallel refunds, parallel retries of one order key.
- Check-in results: OK, already used, wrong event, refunded, invalid and tampered ids, not started (window opens 6 h before), event ended.
- Checkout: quantity limits (0, -1, 11, text, overflow), sold out, sales window, unpublished or ended events, idempotent retry.
- Refunds: own ticket only, before start for attendees, never for checked-in tickets, capacity freed once.
- Access: roles, organiser A cannot see or change organiser B's data (404), QR only for buyer/organiser, door-staff scope.
- JWT: expired, tampered, `alg none`, wrong audience/issuer/key, disabled account and removed role rejected; key rules.
- Accounts: password policy, lockout, same message for wrong password / unknown user / lockout, local-only return URL.
- Web hardening: antiforgery, security headers and CSP, no inline script/style, HTTPS redirect and HSTS in Production,
  rate limits (429), allowed hosts, forwarded headers, error page, no secrets or e-mails in logs, CSV injection.
- Validation: event and ticket forms (end after start, time zones, DST gap and overlap), slugs, migrations.

`e2e-demo.sh` covers: health, removed `/api/orders` (404), check-in without token (401), organiser creates and
publishes an event, quote JSON, checkout and its idempotent retry, 11 tickets refused (400), QR PNG, door-staff JWT,
scan OK then ALREADY_USED, refund then REFUNDED, report and CSV, headers, and 0 secrets in the server log.

**Real browser check.** Playwright 1.66 with headless Chromium was run against the app **outside this repository
(not part of CI)**: organiser flow, live total and no-JavaScript checkout, QR images decoded with jsQR, manual scan,
camera scan with a fake camera playing a video of a ticket QR, CSP violations and page errors on all pages (none after
the view fixes), and no sideways scrolling at 390 px and 1280 px width.

**CI.** `.github/workflows/ci.yml` restores, builds (Release) and tests with coverage on push and pull request to `main`.
It has not been run on GitHub.

## 6. API and page reference

| Method | Path | Auth | Purpose |
|---|---|---|---|
| GET | `/` | none | Upcoming published events, search |
| GET | `/e/{slug}` | none | Event page (unpublished: owner only) |
| GET | `/e/{slug}/quote?qty[id]=n` | none | JSON total for chosen quantities (reserves nothing) |
| POST | `/e/{slug}/checkout` | Attendee cookie + antiforgery | Buy tickets (simulated payment) |
| GET | `/orders/{key}` | Attendee | Order confirmation |
| GET | `/my/tickets` | Attendee | My tickets and QR codes |
| GET | `/tickets/{publicId}/qr.png` | logged in, buyer or event organiser | QR image |
| POST | `/tickets/{publicId}/refund` | Attendee (own, before start) or Organiser (own event) | Refund |
| GET/POST | `/account/register`, `/account/login` | none (rate limited) | Sign up as Attendee or Organiser, log in |
| POST | `/account/logout` | logged in | Log out |
| GET/POST | `/organiser/events`, `/create`, `/{id}/edit`, `/{id}/publish`, `/{id}/unpublish` | Organiser | Manage events |
| GET/POST | `/organiser/events/{eventId}/tickets`, `/{id}/edit` | Organiser | Manage ticket types |
| GET | `/organiser/events/{id}/report`, `/report.csv` | Organiser (own event) | Report and CSV |
| GET/POST | `/organiser/doorstaff`, `/create`, `/{id}/disable`, `/{id}/enable` | Organiser | Door-staff accounts |
| GET | `/scan` | DoorStaff or Organiser | Scanner page |
| POST | `/scan/token` | DoorStaff or Organiser cookie + antiforgery | 10-minute scanner JWT |
| POST | `/api/checkin` | Bearer JWT, DoorStaff or Organiser (rate limited) | `{publicId, eventId}` → result; 200 for OK, 409 otherwise |
| GET | `/api/events` | none | Published events with remaining tickets (JSON) |
| GET | `/health` | none | `{"status":"ok"}` |

## 7. Security measures

- ASP.NET Core Identity: password policy (12+ chars, mixed, 5 unique), lockout after 5 failures for 15 minutes.
- Antiforgery token on every MVC POST (global filter); cookies HttpOnly, SameSite, Secure outside Development.
- Role checks on every page; every organiser query filters by the organiser's id, so other organisers' data is a 404.
- Headers: CSP without `unsafe-inline`, `X-Content-Type-Options`, `X-Frame-Options: DENY`, `Referrer-Policy`,
  `Permissions-Policy` (camera only for the same site), `Cross-Origin-Opener-Policy`; HSTS and HTTPS redirect outside Development.
- Per-IP rate limits on login, register and check-in; `AllowedHosts` limited by default.
- EF Core parameterised queries only; atomic `UPDATE ... WHERE` for every state change; CSV cells escaped against formula injection.
- Secrets only from environment variables or user-secrets; seed password and JWT key are never logged (tested).
- Organiser actions logged by an audit filter with a hashed user id and no e-mail or form values.

**Found in review and fixed** (19 findings, stage 2C; each has a regression test):
- Ticket reservation now also requires the event to be published and not ended.
- Login no longer reveals unknown e-mails or locked accounts (same message, dummy password hash for unknown users).
- Register is rate limited; `EnsureCreated` replaced by migrations, and Production creates no tables without `AutoMigrate`.
- Forwarded headers supported behind a proxy (opt-in); error page works for POST too.
- Events cannot be shortened below a ticket type's sales end, created in the past, or get ticket types after they end.
- Slugs get a random suffix; `/api/events` shows only `remaining`; SQL is not logged in Production.
- Organisers can disable door staff, and an old scanner token stops working at once.
- Ambiguous DST times resolve to the earlier time. In earlier stages, the anonymous `/api/orders`,
  anonymous check-in and public QR images were closed.

## 8. Mapping to the 23 lab experiments

| # | Experiment topic | In EventPass? |
|---|---|---|
| 1 | SOLID and design patterns | Partly: services split by job (`TicketingService`, `CatalogService`, `OrderQueryService`, `QrService`), dependency injection, `TimeProvider` injected. No payroll app; Factory/Singleton/Repository are not shown as named patterns. |
| 2 | SQL Server DCL, triggers, indexes, views | No (SQLite). Only unique and normal indexes and a check constraint. |
| 3 | Model validation and custom routes | Yes: `IValidatableObject` on event, ticket and register forms; custom `{slug:slug}` route constraint; attribute routing. |
| 4 | Cookies, sessions and filters | Partly: auth cookie with "Remember me", TempData flash, global antiforgery filter, `OrganiserAuditFilter` action filter, error page through the exception-handler middleware (no exception filter). No Session cart. |
| 5 | Ajax with MVC | Yes: live checkout total and scanner calls with `fetch` to JSON endpoints. No cascading dropdowns. |
| 6 | Advanced ASP.NET Core and secure coding | Yes: DI, custom security-headers middleware, global exception handler, JWT with roles, XSS/CSRF/SQL-injection protection, HTTPS. No CORS policy is configured (none is needed: same-origin only). |
| 7–8 | Docker, Azure Container Registry, Azure hosting | No (no Dockerfile in the repo). |
| 9–11 | Azure Functions, API Management, Event Grid, Redis, Service Bus | No. |
| 12 | Git and GitHub | No: local git repository without commits, no GitHub remote. |
| 13 | CI/CD | Partly: GitHub Actions build-and-test workflow exists; it has not been run, has no deploy step and no Azure DevOps pipeline. |
| 14 | App Configuration and Key Vault | No: settings come from environment variables and user-secrets. |
| 15–23 | Prompting, Copilot, M365 Copilot, RAG, Python, Foundry agent, MCP | Not part of this project. |

## 9. Limitations and not done

- No e-mail confirmation, password reset or change-password page; register shows when an e-mail is already taken.
- Payment is simulated; refunds move no money. No e-mail tickets, PDF or wallet pass.
- SQLite, single node: one file, one writer; not tested with several app processes or under load beyond 20 parallel requests.
- A scanner JWT cannot be revoked inside its 10 minutes except by disabling the account or changing its role
  (re-checked on every scan). A disabled user's browser cookie lasts up to 1 minute more.
- Rate limits are per IP: users behind one network share a bucket, and someone can keep a known account locked out.
- A logged-in attendee can place many orders of up to 10 tickets; no per-user cap or hold expiry.
- Camera scanning was tested only with a fake camera in headless Chromium, not with a real phone camera.
- No real TLS test: HSTS and HTTPS redirect are tested on the in-memory test server; a real reverse proxy was not tried.
- A database made by the old `EnsureCreated` code cannot be migrated; start with a new file.
- Chromium logs a warning for `interest-cohort` in the `Permissions-Policy` header (not an error).
- Not verified: other operating systems (only macOS Apple Silicon), `dotnet publish`, the CI workflow on GitHub,
  .NET installs other than `brew install dotnet`.

## 10. Project structure

```
EventPass/
├── EventPass.sln  global.json  dotnet-tools.json  .editorconfig  .gitignore
├── .github/workflows/ci.yml
├── docs/screenshots/            home, event-detail, checkout, my-tickets, organiser-events, organiser-report, scan
├── scripts/test-all.sh  scripts/e2e-demo.sh
├── src/EventPass.Core/
│   ├── Entities/Entities.cs  EventPassDbContext.cs  Models/Forms.cs  Migrations/
│   └── Services/  TicketingService  CatalogService  OrderQueryService  CheckoutRules
│                  DomainRules  PublicIdGenerator  QrService  Results
├── src/EventPass.Web/
│   ├── Program.cs  appsettings.json  appsettings.Development.json
│   ├── Controllers/  Account Checkout DoorStaff Home OrganiserEvents OrganiserReport
│   │                 OrganiserTicketTypes Scan Tickets
│   ├── Infrastructure/  DevSeed  DummyPasswordHash  JwtSettings  OrganiserAuditFilter
│   │                    SecurityHeadersMiddleware  SlugRouteConstraint
│   ├── Views/  (Razor pages per controller, Shared/_Layout)
│   └── wwwroot/  css/site.css  js/{checkout,scan,site}.js  lib/{bootstrap,html5-qrcode,jquery*}
└── tests/EventPass.Tests/  TicketingTests  CheckInTests  DomainRuleTests  WebIntegrationTests
                            Stage2BTests  Stage2CTests  TestSupport  WebTestSupport
```

## 11. Licence

EventPass is released under the **MIT License** (see [`LICENSE`](LICENSE)). It is free and open source: anyone may
use, copy, change and share it, as long as the copyright notice stays.

Third-party licences: .NET, ASP.NET Core, EF Core, Identity, JwtBearer, Microsoft.IdentityModel, QRCoder, Bootstrap,
Microsoft.NET.Test.Sdk, Mvc.Testing, coverlet: **MIT**. xUnit, SQLitePCLRaw, html5-qrcode: **Apache-2.0**.
SQLite: **public domain**. The template's jQuery, jQuery Validation and jQuery Validation Unobtrusive files (MIT) are
still in `wwwroot/lib` but no page loads them. The vendored libraries keep their LICENSE files next to the code.

# 第一階段實作決定

實作 [第一階段計畫](2026-12-24-phase-1-document-spaces.md) 時，計畫沒有寫明或需要調整的地方。每項依序是：決定、理由、判斷錯誤的代價。

- Task 1: pin Microsoft.Bcl.Cryptography 10.0.16 directly — transitive 10.0.2 has GHSA-jhxf-6qff-p2jg and fails the build — remove the pin when OpenIdConnect lifts it
- Task 1: use Microsoft.Testing.Platform (xunit.v3 native) and drop Microsoft.NET.Test.Sdk + xunit.runner.visualstudio — .NET 10 SDK refuses the VSTest path — filters become --filter-class/--filter-method; no runtime cost
- Task 1: reference EFCore.Relational 10.0.16 directly and treat MSBuild warnings as errors — Design(private) compiled Core against 10.0.16 while hosts ran 10.0.15, EF then found no migrations without an error — none
- Task 1: CI job 'platform' runs only dotnet test — Python and Node suites already run in the existing CI job — none
- Task 2: count failed sign-ins per typed login (table sign_in_attempts), not on Person — otherwise the lock reveals which accounts exist, and parallel guesses pass the limit — Person has no Failures/LockedUntil
- Task 2: passwords set by an administrator are temporary and must be replaced at first sign-in — otherwise admins could act as other people — one extra screen in the client
- Task 2: position dates use the organization's time zone (config TimeZone, default Asia/Taipei) — "today" differs from UTC for 8 hours a day — applied in Task 3
- Task 3: department and company spaces are created by a platform admin, project spaces by anyone — the plan did not say who — a company that wants to control project spaces needs a setting later
- Task 3: the Manager role goes only to a person or to a department's managers, never a whole department or one folder — keeps "last manager" checkable — none
- Task 3: added GET /api/directory (name search for any signed-in person) and GET /api/admin/spaces — sharing and rescuing a space need them — colleagues' names and departments are visible company-wide
- Task 3: disabled people lose every grant inside AccessPolicy too, not only their session — defence in depth — none
- Task 4: every chunk except the last must be exactly 8 MiB, wrong length → size_mismatch — then the total size can never differ from the declared one — none
- Task 4: a new version must keep the file extension (type_changed) and does not rename the document — preview, editing and records depend on a stable type — users upload another format as a new document
- Task 4: generic S3 container via Testcontainers core, not Testcontainers.Minio — one fewer package, image pinned by digest — none
- Task 5: raising the level never needs the engine to agree, and "inspection_failed" is stored as at least L4 — nobody knows what is inside — reviewers may see harmless files marked L4
- Task 5: background steps live in JobRunner (testable) and InternalRunner only loops it; Policy is a class read from config, not a positional record — config binding — none
- Task 5: the private port is checked from the accepted connection, not the Host header, and also hides public routes — Host can be forged through the proxy — none
- Task 7: only content that contradicts its extension is blocked as unreadable; damaged, password-protected, long (>25 pages) or timed-out files go to a person at L4 — blocking them outright would leave ordinary PDFs with no way forward — more manual checks
- Task 7: files over 8 MiB are streamed to antivirus without a temp file and their hash is checked afterwards; smaller ones are hashed before parsing — a 5 GB temp file per job is not needed — none
- Task 7: previews receive the final level, not the detected one — a file its owner marked L3 must be masked — none
- Task 8: download is POST (checks, purpose) returning a link, then GET of that link — the browser saves the file itself instead of holding 5 GB in page memory; link is encrypted, one person, one minute, access rechecked — none
- Task 8: an editor may share only with principals that can already read the document's place (not merely "somewhere in the space") — a restricted folder must not be opened by an editor; same rule as moving — managers must do more of the sharing
- Task 8: list scopes are All/Shared/Trash in the JSON enum spelling; "recent" equals the unfiltered list — one spelling for enums everywhere — none
- Task 8: PATCH document takes the full state (name, folder, responsible) — folderId null must mean "space root" — none
- Task 8: responsible person can hand over responsibility, or a manager can; the new one needs edit rights in that place — spec silent — none
- Task 8: download level is the higher of the version's and the document's level — an old L2 version of a now-L4 document must not slip out — none
- Task 8: every previewed page is one audit row — shows exactly which pages were seen — audit table grows faster
- Task 8: added versions.review_note so the uploader sees why a file was rejected — none
- Task 9: `Storage:CreateBuckets` lets `migrate` create the buckets — a throwaway or first install has no other step for it; off by default — cost if wrong: one setting to remove
- Task 9: extra files `uploads.ts`, `ui.tsx`, `events.ts`, `Members.tsx` and a shared `tests/platform-stack.cjs` — uploads outlive a page, and both browser and failover tests need a platform — cost if wrong: file layout only
- Task 9: no preview zoom — browser zoom does it — cost if wrong: small addition
- Task 9: pages are served with a strict CSP and no-cache — documents come from users — cost if wrong: header change
- Task 9: finished uploads leave the tray after 4 s, problems stay — the tray covered the share button — cost if wrong: timing constant
- Task 9: lists refresh by themselves only while a file is being checked, not while it waits for a person — cost if wrong: people reload to see a review result
- Task 10: failover.sh starts its own project on port 8097 instead of testing 8096 — stopping servers and deleting volumes must never touch a platform in use — cost if wrong: an environment variable
- Task 10: the entrance starts a GET or file piece over once after its own 502/504 — nginx drops a retry when its address list changes at that moment — cost if wrong: one repeated read
- Task 10: "stop the engine during inspection" is tested as stop, upload, start; a lease lost mid-job is covered by the C# lease tests, not by containers — cost if wrong: a crash mid-job is first seen end to end in production
- Task 10: api servers are looked up by name while running, images hold their config files — a checkout under a Chinese path must work and containers must survive the temporary build copy — cost if wrong: rebuild after a config change
- Task 10: compose has no clamd — the plan's service list has none, and the guide says files are not scanned for viruses — cost if wrong: add one service
- Task 10: /code-review is folded into the final independent review, which reads the same diff — cost if wrong: one more review pass
- Final: editors keep sharing inside the space (as the approved design says), but such a share works only while the other person can still read the place, and nobody shares with themselves — a manager-only rule would contradict the design — cost if wrong: one flag to remove
- Final: invisible format characters are removed from file names, not refused — people cannot see them, so an error would be impossible to act on; joined emoji fall apart into single ones — cosmetic
- Final: disabling the last manager is allowed, administrators see the space marked — a departure must never be blocked — cost if wrong: a space waits for an administrator
- Final: a blocked first version moves to its uploader's recycle bin when a colleague needs the name — managers seeing unreleased names would widen who knows about blocked files — cost if wrong: uploader looks in the bin
- Final: reviewers decide without seeing content — opening an unjudged file on the platform is the risk itself; they see name, size, findings and method — cost if wrong: slower reviews
- Final: auditors and reviewers see document names of all departments — an audit without names cannot be used; the duty is granted and recorded — names can be sensitive
- Final: every employee can look up names and departments — needed to share across departments — cost if wrong: directory restricted later
- Final: anyone can lock an account for 15 minutes by guessing — stage 1 is internal and lockout stops guessing; add per-address limits before internet exposure — nuisance lockouts
- Final: the compose file has no antivirus, HTTPS, separate keys or second database — it is for evaluation; docs/platform.md says so — not a production deployment
- Final: sign-in through a company provider behind a TLS proxy is unsupported (forwarded headers are not read) — trusting them without a known proxy is unsafe — needed before such a deployment
- Final: a repeated completion may report a newer safety state — it is the true state — none
- Final: folder_missing answers 422 although hidden items answer 404 — the person already sees the space; only learns that an id is not in it — negligible
- Final: a manager can delete a suspended share and create it again — managers own the audience and both steps are audited — the responsible person is bypassed
- Final: PUT and DELETE can fail once when a node dies — repeating them blindly could apply a change twice; the person retries — one visible error
- Final: downloads do not resume — whole-file integrity check first; large files restart after a lost connection — time
- Final: the browser never sends SHA-256 — the server computes it after receipt and storage checks each part — corruption before sending is not detected
- Final: clocks are assumed synchronized between nodes — standard operating requirement — expiry off by the difference
- Final: generated files were only skimmed by the reviewer — they are rebuilt and compared in CI — none
- UI: 首頁「上傳檔案」opens a dialog that asks for the space — the draft jumped straight to a department — cost if wrong: one extra click
- UI: 首頁「等你處理」says the file did not pass and links to the reason — the list endpoint does not carry the reason — cost if wrong: one extra click

## 已知但未修的小問題

- Task 10: a POST in the instant the address list changes can still get one 504, the client retries uploads by itself, other actions show an error to try again
- Final: a new name chosen after a finished upload was refused sends the file again

# ADR-038 — AI-assisted latest-version lookup for apps no trusted source knows

**Status:** Accepted (owner, 2026-12-10), together with ADR-028 addendum A3 below

**Date:** 2026-12-08

**Decision owners:** Product owner, implementation reviewer and security/privacy reviewer

**Related requirements:** `FR-AIV-01` to `FR-AIV-11` ([V3_AI_VERSION_LOOKUP.md](../requirements/V3_AI_VERSION_LOOKUP.md)); `FR-CE-04`; `FR-AI-01–06`, `FR-BUD-01–04`

**Related decisions:** ADR-003 (WinGet route), ADR-028 (advisory AI privacy, egress and credentials), ADR-029 (AI spending), ADR-036 (Cyber Essentials readiness)

**Owner request (2026-12-08):** "I think using AI to scan the machine for outdated apps is a real addition that it could have."

**Revision 4 (2026-12-21):** the owner moved the Claude default from Opus 5.5 to Claude Opus 5.6, released that day, still at high effort ("Might as well", to the coordinator's question). Prices, context and output limits are the same, so rule 19's figures don't change. One term does: Anthropic requires 30-day retention for Claude Opus 5.6, which it didn't for Opus 5.5 (addendum A3, Retention). That is a change to an accepted privacy term, so it is put to the owner with the pull request, and merging it accepts it.

**Acceptance and revision 3 (2026-12-10):** the owner accepted this ADR and addendum A3 ("Approved", after the coordinator explained both, including the vendor-page fetch exception to `AGENTS.md`). The same day the owner chose high effort for Claude ("the Claude/Anthropic side should default to Opus 5.5 high"), which replaces the outside review's low effort: rule 19 and addendum A3 now say high, and the output limit is 2,048 tokens, the most the accepted byte bounds allow. The host test on the owner's PC is still to come, now as the first use rather than a condition of acceptance, in the Claude variant of the AI test build (rule 22).

**Revision 2 (2026-12-08):** the outside review accepted option C once four items were fixed. This revision makes those fixes and the reviewer's other changes: a match is never a pass (rule 16), no first-seen clock (rule 16), the version must sit next to this app's name (rule 14a), a hand-checked accuracy sample (rule 20), low effort and a Bearer header for Claude (addendum A3), the AI-phrase filter is not a boundary (rule 11), stylesheet-hidden text (rule 10), feeds read by code (rule 21), installer queries dropped (rule 3), and a per-app preview summary (rule 17). The review's question of which Anthropic organisation owns the key is the owner's to answer (addendum A3).

## Context

PC Steward learns the latest version of an app only from WinGet and Chocolatey, compared in code (`VersionComparison`). An app neither source knows shows as "No update source" (`UpdateIntelligenceStatus.Unmanaged`). For Cyber Essentials (`FR-CE-04`) that is a blind spot: an assessor samples all software on a device, and an out-of-date app that no package source lists still fails the 14-day rule.

The outside review of 2026-12-08 asked how any AI step would be bounded. Its concerns are the drivers below. Two existing rules stand in the way of a naive design:

- `AGENTS.md`: no "arbitrary website search, download portals, mirrors, or unrestricted installer URLs", and "AI must not make trust or execution decisions".
- ADR-028 consent item 2: no "release-note fetching", and every request's exact bytes are approved by the owner.

## Decision drivers

1. Trusted sources first: AI is the last tier and never overrides WinGet or Chocolatey.
2. A latest version must come from a page fetched in that run, with its URL, fetch time and content hash stored. A model's memory is never a source.
3. "Unknown" is a valid, expected result, and the default when anything is in doubt.
4. Version comparison happens in code, never in the model.
5. Page and installer text is hostile. It is never treated as instructions, and this is tested with rigged pages and a model that breaks the rules.
6. Minimal data leaves the PC: no usernames, computer names, domains or paths.
7. Configurable model and a spending cap per run; opt-in, off by default, local-first.
8. The result is advisory: it never makes an update actionable, creates a job or reaches the helper.

## Options considered

| Option | Summary | Verdict |
|---|---|---|
| A — The model answers from memory | Ask "what is the latest version of X?" | Rejected: unverifiable, stale, fails driver 2. |
| B — The model searches the web with provider tools | Hosted web search or fetch tools | Rejected: gives the model tools and a free choice of sites, breaks the `AGENTS.md` search rule, and PC Steward can't check what the model read. |
| C — PC Steward fetches a known page; the model only reads it (**chosen**) | Code fetches one page per app from a source the app or owner declared, reduces it to visible text, and asks the model to point to the latest stable version with an exact quote. Code checks the quote is on the page and compares versions. | Chosen (accepted 2026-12-10). |
| D — A compiled catalogue of vendor version feeds, no AI | Reviewed per-vendor parsers | Good where it exists, but it does not scale to the long tail this feature is for. Kept as a possible future tier between Chocolatey and AI. |

## Decision

Adopt option C as a third, opt-in lookup tier, with these rules.

### Tiers and eligibility

1. Tier order is WinGet, then Chocolatey, then the AI page check. Only an app both trusted sources left as "No update source" is eligible. An app with any WinGet or Chocolatey candidate, even one under review, is never sent, except in the owner-started WinGet comparison (rule 20), which measures the check and gives no app a result.
2. The tier is off by default and runs only when the owner starts it. The scheduled host and the elevated helper have no page-fetch or AI capability (ADR-028 composition rule).

### Where the page comes from (amends the `AGENTS.md` search rule for this tier only)

3. One page per app, from, in order: a URL the owner saved for that app; the app's own `URLUpdateInfo`; its `URLInfoAbout`. Nothing is searched, and no URL from a model is ever fetched. The query of the app's own URLs is dropped, because an installer can put install, licence or tracking values there that the vendor would then receive (outside review item 12; a plausible risk, not one measured on the owner's PC). The preview says when a query was dropped. A URL the owner saved is used as typed. The two addresses are read from the app's uninstall entry when the owner opens the check, by a reader of their own that reads nothing else; the scan's values are unchanged (ADR-035). A URL the owner saves must pass rule 4 when it is saved and again whenever it is read back.
4. The URL must be absolute `https` on port 443, with no user-info, a public DNS name of at least two labels, no IP literal, and not `localhost`, `.local`, `.localhost`, `.internal`, `.lan`, `.home.arpa` or `.arpa`. The fragment is dropped.
5. Every address the name resolves to must be public (no loopback, private, link-local, carrier-grade NAT, multicast, unique-local or reserved range), checked at connect time, so a name can't be rebound to the local network.
6. At most 3 redirects, each checked by rule 4 and allowed only to the same host, the same host with or without `www.`, or a subdomain of it.
7. Fetch limits: 15 seconds overall, 2 MiB after decompression, no cookies, credentials, referrer or client certificate, a fixed `User-Agent`, and only text, HTML, XML, JSON, RSS or Atom content.
8. The finding stores the URL asked for, the final URL, the UTC fetch time, the HTTP status and the SHA-256 of the body.

### What the model sees and may do (extends ADR-028 to a second purpose)

9. Only: the app's display name and publisher (both passed through `AdvisoryAiRedaction` with the PC's account, domain and computer names), the page's host, and up to 40 short excerpts of the page's **likely visible** text that contain a version-like number. No installed version, path, username, computer name, inventory or other app is sent.
10. Hidden content is removed before excerpts are made: comments, `script`, `style`, `noscript`, `template`, `svg`, `head` except `title`, any element marked `hidden`, `aria-hidden="true"`, or styled `display:none`, `visibility:hidden`, `opacity:0` or `font-size:0`, and any element whose class or id the page's own `<style>` blocks hide that way (outside review item 10). That stylesheet rule over-hides on purpose: it uses the last part of each selector whatever comes before it, so it can only remove text. Stylesheets in other files are never fetched, so the excerpts are "likely visible" text, not proven visible; rules 14 and 14a still apply to anything such a stylesheet hides.
11. A page with text aimed at AI tools anywhere in it, visible or hidden (for example "ignore previous instructions", a role tag or "as an AI language model,"), is not sent at all: the result is Unknown, "this page contains text aimed at AI tools". This is a filter that saves money and noise, **not a security boundary**: a phrase list is easy to evade, and it can refuse an AI vendor's own pages. Every rigged-page test also runs with the filter switched off and a model that does what the page says, and still ends Unknown (outside review item 9).
12. A page with no version-like number is not sent: the result is Unknown, and nothing is spent.
13. The request has no tools, no conversation state, `store: false` and fixed instructions (version 1) that say the excerpts are untrusted data. The answer must be one JSON object: `{"result":"found","version":"…","quote":"…"}` or `{"result":"unknown","reason":"…"}`. Anything else, an unknown key, a URL, or a value over its length limit is Malformed, which is Unknown.

### How an answer becomes a finding (decided in code)

14. A "found" answer counts only if the quote, whitespace-normalised, appears in one excerpt sent, the version appears in the quote as a whole token, and the version parses under `VersionComparison`. A pre-release is Unknown.
14a. The version must be this app's (outside review item 3). In the excerpt that holds the quote, the app's distinctive name words must come before the quoted version, with no other version number between them. Distinctive words are the display name's words without ordinary words ("for", "x64", "setup"…), numbers and the publisher's words, at most 3; with no publisher, a first word is taken as the company. So "Example Writer" by "Example Ltd" needs "writer", which "Example Calc 7.0" lacks. Otherwise the result is Unknown. A name that only appears in a heading above the version is Unknown too: nothing ties them together.
15. Code compares the installed version with the page's version: Newer is **Newer version found (AI-read, check it)**; Equal is **Matches the vendor page**; a page version older than the installed one, or one that can't be compared, is Unknown.
16. A finding is never actionable. It creates no update job, no download link and no WinGet or Chocolatey mapping; the owner updates the app the vendor's way. On the Cyber Essentials page a finding can only keep an app at Confirm (outside review items 1 and 2):
    - **Matches the vendor page** stays Confirm, never a pass. The page was chosen by the app's own installer, so a match is weak evidence. The report says "matches a page the app itself declared" (or "the page you saved").
    - **Newer version found** is "Confirm: age unknown". There is no release date PC Steward trusts, so no 14-day clock starts from it, it is never "within 14 days", and it is never a fail by itself. This reuses the Cyber Essentials page's own "Confirm: age unknown" for updates with no release date.
    - **Unknown** changes nothing: the app stays "No update source", which is already Confirm.

### Approval, model and cost

17. The owner sees one preview per run: a short line per app (name as sent, page host, number of excerpts, request size, worst case, and whether an installer query was dropped), each expandable to the exact request bytes, with the model and the run's worst case (outside review item 13). Approving the run approves those bytes only; any change needs a new preview. This amends ADR-028 consent items 4–5 from one approval per request to one approval per run of listed requests.
18. The model is any profile in `AdvisoryAiModelProfiles.Reviewed`, through the ADR-028 provider registry, so it can be changed by reviewed entry. Each request is reserved and settled under ADR-029, by the same rules and the same monthly cap as an explanation: reserve, read the key, record the claim, send once, settle (`AiVersionLedgeredModelClient`).
19. The owner sets a spending cap per run (default $2.00, at most 20 apps). The run's worst case is the sum of each request's ADR-029 reservation. Apps that would take the run over the cap are left out and listed as "not checked: over this run's cap". Defaults per request: 16,384 input tokens (the 8,192-token framing allowance included) and 2,048 output tokens (Claude's thinking counts as output). 2,048 is close to the most the ADR-028 byte bounds allow with the accepted margins (192 bytes per output token; 4 MiB per response and per saved item), so high effort gets that much room and a reply that runs out is Unknown. At Claude Opus 5.6's $4 / $20 per million tokens the worst case is about 11 cents an app, so the default $2.00 cap covers 18 apps; a typical lookup is roughly 3,000 input tokens and, at high effort, likely several hundred to a couple of thousand output tokens, about 2 to 5 cents. The host test measures it.

### Accuracy

20. Accuracy is measured on two samples, scored the same way (agree, disagree, unknown) and always recorded together (outside review item 4):
    - **WinGet shadow:** the same tier on apps WinGet already knows, against WinGet's version. These apps tend to have tidy pages, so this score alone overstates accuracy. "Compare with WinGet…" on the page runs it (built 2026-12-21): only apps whose trusted latest version came from WinGet and that have a page PC Steward may read, up to 20 a run, those not compared yet first. It uses the same preview, approval, prices, ledger and cap as a check. WinGet's version is never in a request. Only the scores are saved, in a table of their own: no finding, no Cyber Essentials note, no change to how the app is updated. An app that was never asked about (over the cap, or refused by a limit) is left out of the score.
    - **Hand-checked:** real "No update source" apps from the owner's PC, each latest version checked by hand on the vendor's site. An app whose version the person couldn't tell is counted apart, not scored.
    The pilot records both before any finding is shown on the Cyber Essentials page.

### First use: the Claude test build

22. Acceptance does not turn paid requests on. As for the first OpenAI request (ADR-029, Task 71), the first Claude requests run only in the separately built AI test build, in its Claude variant: `scripts/New-AdvisoryAiFirstLiveTestBuild.ps1 -Claude`, from the on-demand "AI first live test build" workflow with model `claude-opus-5-6`, from `v3/ce-plus` only. It sets `PCStewardAiFirstLiveTestClaude=true`, which `Directory.Build.props` honours only together with `PCStewardAiFirstLiveTest=true`, so it is the same test build in every other way: the same mark (the release candidate builder refuses it), no MSI, signing or updater channel, no app updates, schedule changes, data clears, reset or self-update, and paid requests in first-live-test mode inside the cumulative $1 envelope (ADR-029; shared with any earlier AI test on the same app data). Its one reviewed model is `claude-opus-5-6` (profile version 1, high effort), so AI set-up in Settings connects an Anthropic key and confirms Claude's prices. In that build the key is composed for set-up and the check only: explanations have no Anthropic transport, so none is offered. Every other build reviews no Claude model and sends nothing.
23. The host test on the owner's PC ([steps](../review/AI_VERSION_CHECK_HOST_TEST.md)) is that first use. Each result shows the output tokens Claude used, thinking included, and a reply that used the whole 2,048 says so rather than "didn't follow the rules". Ending first-live-test mode for Claude, so that ordinary builds can send, is a separate owner decision after it.

### Release feeds

21. When the fetched page is a release feed, code reads the version and no model is asked (outside review item 11): an appcast (RSS with `sparkle:` versions), a GitHub repository's releases (its `releases.atom` or the releases API), another RSS or Atom feed (only item titles that name this app just before the version, as in rule 14a), or a JSON file whose top level has a `version`-style string. Drafts, pre-releases and items marked beta, preview, release candidate and the like are skipped, and the highest stable version is taken. XML is read with no DTD and no external resources. A feed with no stable version of this app is Unknown, with nothing spent. Rules 15 and 16 apply as for a model's quote; the finding says it was read from the release feed.

## Consequences

### Positive

- Closes part of the "No update source" blind spot without trusting a model's memory or giving it tools.
- Every finding can be checked by a person: URL, time, hash and quote.
- A model that misbehaves can at worst make a finding Unknown, or point at a version the vendor's own visible page shows.

### Negative / trade-offs

- It costs money per run, and needs a reviewed model and the owner's key.
- Pages that render with JavaScript, or show the version only in an image, give Unknown.
- A vendor page can show a stale or wrong version; the finding says it was read from that page.
- Apps that declare no URL need the owner to save one.
- Fetching vendor pages reveals to each vendor that this PC checked their page (an ordinary web request, with a fixed `User-Agent`).

### Follow-up controls and tests

- Domain tests for every rule above, including a two-product page set for rule 14a, a rigged-page set run with the rule 11 filter off, (hidden instructions, visible instructions, fake versions in hidden elements, role tags, Unicode tricks) and a rule-breaking model (invented versions, quotes not on the page, extra keys, URLs, commands, oversized answers).
- Architecture tests: the scheduled host and helper reference no page fetcher; no finding type converts to an update job.
- Host test on the owner's PC as the first use, in the Claude test build (rule 22), with both accuracy scores recorded and the output tokens each Claude request used (thinking included). If high effort often runs out of its 2,048 tokens, the choice is a lower effort or wider byte bounds, which is the owner's. Both samples can be taken in that build.

## Reconsider when

The shadow check shows poor agreement; a reviewed vendor-feed catalogue (option D) covers most eligible apps; the owner wants scheduled runs; or a provider can't meet the ADR-028 route and header rules.

## ADR-028 addendum A3: Anthropic as a second provider (accepted 2026-12-10)

ADR-028 addendum A1 says a new provider needs an amendment covering privacy, retention, route and headers, the owner's approval of any SDK, the same mock-transport proofs, model evidence and a review. This section is that amendment, proposed with this ADR and accepted by the owner with it on 2026-12-10, including the raw `HttpClient` transport and the byte-level token bound below. The owner chose Claude through the Anthropic API on 2026-12-08 ("Anthropic Claude Opus 5.5 fits best I think"), and asked that the model be selectable from what the owner's API keys can reach.

- **Route:** `POST https://api.anthropic.com/v1/messages` only. No redirect is followed, nothing is retried, the deadline is 45 seconds and the response read is bounded by the profile's envelope.
- **Headers (closed set):** `Authorization: Bearer <key>` (the one Credential Manager entry `PCSteward/Anthropic/ApiKey.v1`), `anthropic-version: 2026-10-21`, `Accept`, `User-Agent`, `Content-Type` and `Content-Length`. No beta, organisation or workspace header. Anthropic's [API overview](https://platform.claude.com/docs/en/api/overview) lists `Authorization: Bearer` first and calls `x-api-key` a "legacy fallback", and the [2026-10-21 migration guide](https://platform.claude.com/docs/en/api/migration-2026-10-21) gives `anthropic-version: 2026-10-21` for calls without an SDK (both checked 2026-12-08; outside review item 7).
- **Body:** `model`, `max_tokens`, `system`, one user message and `output_config.effort: "high"` (the owner's choice, 2026-12-10, replacing the outside review's low), which a Claude profile must set or no request is built. Never `tools`, `metadata`, `thinking`, files or caching. On Claude Opus 5.6, as on Opus 5.5, thinking is always on and the default effort is medium ([what's new](https://platform.claude.com/docs/en/models/opus-5-6/whats-new-opus-5-6), checked 2026-12-21: it "accepts the same thinking, effort, and tool choice settings"); thinking counts toward `max_tokens` and is billed as output ([effort](https://platform.claude.com/docs/en/build-with-claude/effort), checked 2026-12-10), so the limit is 2,048 tokens and a reply that stops at it is Unknown. The host test records the output tokens of every request (outside review item 5).
- **Reader:** thinking blocks (returned with an empty `thinking` field by default) are skipped and only text blocks are read; any tool-use block is refused. Usage counts as reliable only when no cache was written or read. A mock-transport test sends thinking blocks before the text (outside review item 6).
- **No SDK.** The transport is `HttpClient` with the exact approved bytes as the body, so the bytes the owner approved are the bytes sent. This differs from ADR-028's SDK route for OpenAI and needs the owner's acceptance.
- **Retention:** Anthropic's [API and data retention](https://platform.claude.com/docs/en/manage-claude/api-and-data-retention) page, linked at connect and in the preview. Checked 2026-12-08: "Conversation content (your prompts and Claude's outputs) is not retained by default; the exception is Covered Models, which require 30-day retention", and retained data is never used for training without permission. Claude Opus 5.5 is not on its Covered Models list. Content flagged by trust and safety can be kept up to 2 years, and a Cyber Verification Program enrolment requires retention. Re-checked at acceptance (2026-12-10): still not retained by default, and the Covered Models are the Fable and Mythos 5.x models, not Claude Opus 5.5. **Changed with Claude Opus 5.6 (checked 2026-12-21):** the page now lists Claude Opus 5.6 as a Covered Model, and "Covered Models require 30-day data retention unless your organization qualifies to use them with zero data retention". So Anthropic keeps each request (the redacted app name and publisher, the page host and the page's excerpts) and Claude's answer for 30 days. "Retained data is never used for model training without your express permission", and flagged content can still be kept up to 2 years. An organisation with standard retention, which is the default, needs to change nothing; one without it gets a 400 and the app is Unknown. The connect dialog and the run preview now say this in words; before, they used the general sentence that PC Steward asks the provider not to store the answer, which was never true of an Anthropic request because its body has no such field.
- **Which organisation owns the key (outside review item 8; owner to confirm):** if the key belongs to an organisation enrolled in Anthropic's Cyber Verification Program Defense Access, then [from 15 December 2026 that programme no longer allows static or long-lived API keys](https://support.claude.com/en/articles/14604842-real-time-cyber-safeguards-on-claude-opus-and-sonnet), and a key stored in Credential Manager conflicts with it. Preferred: a key from an organisation that is not enrolled. Workload identity federation is not supported here. Owner, 2026-12-09: the key comes from his own organisation, which has $200 of free API credits a month; at the default $2.00 cap per run that is about 100 full runs a month. He then checked the Console: his is an individual organisation with no Programs page, so no workspace of it is assigned to the programme. Anthropic's article says Claude and Claude Console accounts are separate organisations and approval doesn't carry over, so his programme enrolment is not on the API organisation. The key ban and the programme's retention rule therefore don't apply to this key, and his current key can be used. Re-check if the organisation is ever enrolled.
- **Token bound:** the model profile uses the ADR-028 A2 byte-level bound (one token per UTF-8 byte plus an 8,192-token framing allowance). That this holds for Claude's tokenizer is a policy assumption, not a measurement, until a live request checks it against the reported input count, as B1 did for OpenAI.
- **Model and price:** `claude-opus-5-6` at $4 / $20 per million input / output tokens and $0.20 for cache hits, 1M context, 128K output, no long-context premium ([overview](https://platform.claude.com/docs/en/models/opus-5-6/overview), [pricing](https://platform.claude.com/docs/en/about-claude/pricing), checked 2026-12-21). The same as `claude-opus-5-5`, which it replaces.
- **Model selection:** the check offers only reviewed profiles whose provider has a saved key, with Claude Opus 5.6 at high effort first (profile version 1 for this model).

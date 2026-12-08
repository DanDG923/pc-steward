# ADR-038 — AI-assisted latest-version lookup for apps no trusted source knows

**Status:** Proposed

**Date:** 2026-12-08

**Decision owners:** Product owner, implementation reviewer and security/privacy reviewer

**Related requirements:** `FR-AIV-01` to `FR-AIV-09` ([V3_AI_VERSION_LOOKUP.md](../requirements/V3_AI_VERSION_LOOKUP.md)); `FR-CE-04`; `FR-AI-01–06`, `FR-BUD-01–04`

**Related decisions:** ADR-003 (WinGet route), ADR-028 (advisory AI privacy, egress and credentials), ADR-029 (AI spending), ADR-036 (Cyber Essentials readiness)

**Owner request (2026-12-08):** "I think using AI to scan the machine for outdated apps is a real addition that it could have."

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
| C — PC Steward fetches a known page; the model only reads it (**proposed**) | Code fetches one page per app from a source the app or owner declared, reduces it to visible text, and asks the model to point to the latest stable version with an exact quote. Code checks the quote is on the page and compares versions. | Proposed. |
| D — A compiled catalogue of vendor version feeds, no AI | Reviewed per-vendor parsers | Good where it exists, but it does not scale to the long tail this feature is for. Kept as a possible future tier between Chocolatey and AI. |

## Decision (proposed)

Adopt option C as a third, opt-in lookup tier, with these rules.

### Tiers and eligibility

1. Tier order is WinGet, then Chocolatey, then the AI page check. Only an app both trusted sources left as "No update source" is eligible. An app with any WinGet or Chocolatey candidate, even one under review, is never sent.
2. The tier is off by default and runs only when the owner starts it. The scheduled host and the elevated helper have no page-fetch or AI capability (ADR-028 composition rule).

### Where the page comes from (amends the `AGENTS.md` search rule for this tier only)

3. One page per app, from, in order: a URL the owner saved for that app; the app's own `URLUpdateInfo`; its `URLInfoAbout`. Nothing is searched, and no URL from a model is ever fetched.
4. The URL must be absolute `https` on port 443, with no user-info, a public DNS name of at least two labels, no IP literal, and not `localhost`, `.local`, `.localhost`, `.internal`, `.lan`, `.home.arpa` or `.arpa`. The fragment is dropped.
5. Every address the name resolves to must be public (no loopback, private, link-local, carrier-grade NAT, multicast, unique-local or reserved range), checked at connect time, so a name can't be rebound to the local network.
6. At most 3 redirects, each checked by rule 4 and allowed only to the same host, the same host with or without `www.`, or a subdomain of it.
7. Fetch limits: 15 seconds overall, 2 MiB after decompression, no cookies, credentials, referrer or client certificate, a fixed `User-Agent`, and only text, HTML, XML, JSON, RSS or Atom content.
8. The finding stores the URL asked for, the final URL, the UTC fetch time, the HTTP status and the SHA-256 of the body.

### What the model sees and may do (extends ADR-028 to a second purpose)

9. Only: the app's display name and publisher (both passed through `AdvisoryAiRedaction` with the PC's account, domain and computer names), the page's host, and up to 40 short excerpts of the page's **visible** text that contain a version-like number. No installed version, path, username, computer name, inventory or other app is sent.
10. Hidden content is removed before excerpts are made: comments, `script`, `style`, `noscript`, `template`, `svg`, `head` except `title`, and any element marked `hidden`, `aria-hidden="true"`, or styled `display:none`, `visibility:hidden`, `opacity:0` or `font-size:0`.
11. A page with text aimed at AI tools anywhere in it, visible or hidden (for example "ignore previous instructions", a `system:` role tag or "as an AI"), is not sent at all: the result is Unknown, "this page contains text aimed at AI tools".
12. A page with no version-like number is not sent: the result is Unknown, and nothing is spent.
13. The request has no tools, no conversation state, `store: false` and fixed instructions (version 1) that say the excerpts are untrusted data. The answer must be one JSON object: `{"result":"found","version":"…","quote":"…"}` or `{"result":"unknown","reason":"…"}`. Anything else, an unknown key, a URL, or a value over its length limit is Malformed, which is Unknown.

### How an answer becomes a finding (decided in code)

14. A "found" answer counts only if the quote, whitespace-normalised, appears in one excerpt sent, the version appears in the quote as a whole token, and the version parses under `VersionComparison`. A pre-release is Unknown.
15. Code compares the installed version with the page's version: Newer is **Newer version found (AI-read, check it)**; Equal is **Matches the vendor page**; a page version older than the installed one, or one that can't be compared, is Unknown.
16. A finding is never actionable. It creates no update job, no download link and no WinGet or Chocolatey mapping; the owner updates the app the vendor's way. On the Cyber Essentials page a Newer finding counts as an update waiting (its clock starts when it is first seen) and is labelled as read from the vendor's page by AI.

### Approval, model and cost

17. The owner sees one preview per run: each app, the URL that will be fetched, and (after fetching) the exact request bytes per app, with the model, the per-app worst case and the run's worst case. Approving the run approves those bytes only; any change needs a new preview. This amends ADR-028 consent items 4–5 from one approval per request to one approval per run of listed requests.
18. The model is any profile in `AdvisoryAiModelProfiles.Reviewed`, through the ADR-028 provider registry, so it can be changed by reviewed entry. Each request is reserved and settled under ADR-029.
19. The owner sets a spending cap per run (default $2.00, at most 20 apps). The run's worst case is the sum of each request's ADR-029 reservation. Apps that would take the run over the cap are left out and listed as "not checked: over this run's cap". Defaults per request: 16,384 input tokens (the 8,192-token framing allowance included) and 1,024 output tokens (Claude's thinking counts as output). At Claude Opus 5.5's $4 / $20 per million tokens the worst case is about 9 cents an app; a typical lookup uses roughly 3,000 input and a few hundred output tokens, about 2 cents.

### Accuracy

20. A shadow check runs the same tier on apps WinGet already knows and scores agreement with WinGet's version (agree, disagree, unknown). It is how the pilot measures accuracy before any finding is trusted on the Cyber Essentials page.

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

- Domain tests for every rule above, including a rigged-page set (hidden instructions, visible instructions, fake versions in hidden elements, role tags, Unicode tricks) and a rule-breaking model (invented versions, quotes not on the page, extra keys, URLs, commands, oversized answers).
- Architecture tests: the scheduled host and helper reference no page fetcher; no finding type converts to an update job.
- Host test on the owner's PC before acceptance, with the shadow accuracy score recorded.

## Reconsider when

The shadow check shows poor agreement; a reviewed vendor-feed catalogue (option D) covers most eligible apps; the owner wants scheduled runs; or a provider can't meet the ADR-028 route and header rules.

## Proposed ADR-028 addendum A3: Anthropic as a second provider

ADR-028 addendum A1 says a new provider needs an amendment covering privacy, retention, route and headers, the owner's approval of any SDK, the same mock-transport proofs, model evidence and a review. This section is that amendment, proposed with this ADR. The owner chose Claude through the Anthropic API on 2026-12-08 ("Anthropic Claude Opus 5.5 fits best I think"), and asked that the model be selectable from what the owner's API keys can reach.

- **Route:** `POST https://api.anthropic.com/v1/messages` only. No redirect is followed, nothing is retried, the deadline is 45 seconds and the response read is bounded by the profile's envelope.
- **Headers (closed set):** `x-api-key` (the one Credential Manager entry `PCSteward/Anthropic/ApiKey.v1`), `anthropic-version: 2026-10-21`, `Accept`, `User-Agent`, `Content-Type` and `Content-Length`. No beta, organisation or workspace header.
- **Body:** `model`, `max_tokens`, `system`, one user message and, when the profile sets it, `output_config.effort`. Never `tools`, `metadata`, `thinking`, files or caching. The reader refuses any tool-use block and counts usage as reliable only when no cache was written or read.
- **No SDK.** The transport is `HttpClient` with the exact approved bytes as the body, so the bytes the owner approved are the bytes sent. This differs from ADR-028's SDK route for OpenAI and needs the owner's acceptance.
- **Retention:** Anthropic's [API and data retention](https://platform.claude.com/docs/en/manage-claude/api-and-data-retention) page, linked at connect and in the preview. It says API data is not used for training by default and that inputs and outputs are deleted within 30 days, longer when flagged by trust and safety or required by law. Checked 2026-12-08; re-check at acceptance.
- **Token bound:** the model profile uses the ADR-028 A2 byte-level bound (one token per UTF-8 byte plus an 8,192-token framing allowance). That this holds for Claude's tokenizer is a policy assumption, not a measurement, until a live request checks it against the reported input count, as B1 did for OpenAI.
- **Model selection:** the check offers only reviewed profiles whose provider has a saved key, with Claude Opus 5.5 first. `claude-opus-5-5` is a candidate profile only: it is not in `AdvisoryAiModelProfiles.Reviewed`, and paid requests stay disabled, until the owner accepts this ADR and the bound.

# V3 — AI-assisted latest-version lookup

**Status:** Draft, built behind ADR-038 (Proposed). Nothing here is reachable in a release until the owner accepts ADR-038 and a Claude model profile is reviewed.

**Owner request (2026-12-08):** "I think using AI to scan the machine for outdated apps is a real addition that it could have." Model: Claude through the Anthropic API, Claude Opus 5.5 by default, selectable from the models the owner's API keys can reach.

**Scope:** apps that WinGet and Chocolatey cannot resolve ("No update source"). The check fills that gap. It does not replace either source and never offers an update.

| ID | Requirement | Code | Tests |
|---|---|---|---|
| `FR-AIV-01` | **Tiers, AI last.** Only an app with no update source, no WinGet mapping and no source candidate is eligible. Trusted sources always win. | `AiVersionLookupEligibility` | `AiVersionLookupTests` (eligibility) |
| `FR-AIV-02` | **Fetched page, recorded.** The latest version comes from one vendor page fetched in that run: the owner-saved URL, then the app's own update-info URL, then its about URL. A model never supplies a URL. Fetch rules: https on 443, public DNS name, every resolved address public (checked at connect, no proxy), at most 3 same-site redirects, 15 s, 2 MiB, text only. The finding stores the requested and final URL, fetch time, HTTP status and SHA-256. | `AiVersionSourcePolicy`, `VersionPageFetcher` | `AiVersionLookupTests` (URLs, redirects, addresses); `AiVersionLookupApplicationTests` (fetcher evidence, redirects, size, type) |
| `FR-AIV-03` | **Unknown is valid.** No page, no version on the page, text aimed at AI, a failed or refused call, an answer that breaks a rule, or a version that can't be compared all give Unknown. A page with no version-like number settles without a model call. | `AiVersionFindingRules`, `AiVersionLookupWorkflow` | `AiVersionLookupTests` (decisions); `AiVersionLookupApplicationTests` (settled without a model, failed calls) |
| `FR-AIV-04` | **Comparison in code.** The model's quote must appear in an excerpt sent, the version must be a whole token of that quote, and `VersionComparison` decides newer, equal, older or not comparable. Pre-releases are refused. | `AiVersionFindingRules.Decide` | `AiVersionLookupTests` (decisions) |
| `FR-AIV-05` | **Untrusted text is data.** Hidden content is stripped before excerpts are made. A page with text aimed at AI gives Unknown. The answer is strict JSON with four allowed fields, no links and bounded lengths. Findings are never actionable. | `AiVersionPageText`, `AiVersionAnswerReader`, `AiVersionFinding.IsActionable` | `AiVersionPromptInjectionTests` |
| `FR-AIV-06` | **Minimal data leaves the PC.** The model sees only the redacted app name and publisher, the page host and up to 40 excerpts (280 characters each, 6,000 in total). No username, hostname, path or installed version. | `AiVersionLookupInput`, `AiVersionPageText.Excerpts` | `AiVersionLookupTests` (request body), `AiVersionPromptInjectionTests` |
| `FR-AIV-07` | **Model and cost are configurable.** Any reviewed model whose provider has a saved key, Claude Opus 5.5 first. A per-run cap (default $2.00, at most 20 apps) from ADR-029 reservations; apps over the cap are listed and not sent. | `AiVersionLookupModels`, `AiVersionRunPlan`, `AdvisoryAiProviders.Anthropic` | `AiVersionLookupTests` (model choice, run cap); `AiVersionLookupApplicationTests` (over the cap) |
| `FR-AIV-08` | **Opt-in and local-first.** Nothing is fetched or sent until the owner starts a run. The owner approves one preview of the exact bytes per app. Nothing is sent while paid requests are disabled, the model is not reviewed, or no key is saved; the key is read only after those checks. Only the closed header set goes to the one route, with no redirect or retry. | `AiVersionLookupWorkflow.PrepareAsync`, `AnthropicVersionLookupClient`, `AnthropicMessagesWireFormat`, `AnthropicMessagesReader` | `AnthropicMessagesTests`; `AiVersionLookupApplicationTests` (client) |
| `FR-AIV-09` | **Accuracy is measured.** A shadow check runs the tier on apps WinGet knows and scores agreement before findings count on the Cyber Essentials page. | `AiVersionShadowScore` | `AiVersionLookupTests` (shadow score) |

## Not built yet

- Reading the update-info and about URLs from the registry.
- Storing findings (a migration) and owner-saved URLs.
- The desktop page: preview, approval and results.
- ADR-029 ledger reservation and settlement around each request.
- Showing findings on the Cyber Essentials page and evidence report (after PR #196 merges).
- The host test and shadow score on the owner's PC.

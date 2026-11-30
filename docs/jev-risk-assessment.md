# How to Run the JEV Risk Assessment

This guide explains how the TypeSafe JEV risk assessment works, how to run it,
where its configuration lives, and how it connects to the adversarial review flow.
The governing rules are in the
[specification](adversarial-reviewer-agent-spec.md#6-risk-model-and-decision-record).

## What it does

JEV receives a `low`, `mid`, or `high` classification for each risk factor and
returns one overall classification. The orchestrator validates the answer and
applies the blocking rules independently.

| Factor | Low | Mid | High |
|---|---|---|---|
| Changed code lines (added + deleted) | 0–100 | 101–1,000 | 1,001 or more |
| Coverage of added executable lines | 100% | More than 80% and less than 100% | 80% or less |
| Adversarial findings | 0–2 low, no mid | 3+ low or 1 mid | 2+ mid |
| New static-analysis warnings | 0–1 | 2 | 3 or more |

The boundaries, the pinned JEV model, and the request timeout are in
[`adversarial-review/config/risk-rubric.json`](../adversarial-review/config/risk-rubric.json).
Change the values and the `version` field together so each assessment records
which rubric produced it.

A PR is **eligible** for the low-risk label only when JEV answers `low`, no
unresolved high or critical finding exists, and no sensitive path is changed.
A failed build, test, or required
static-analysis check blocks before JEV runs. If JEV is unavailable, times out,
or returns an unexpected answer, the result is recorded as `unavailable` or
`invalid`, is not retried, and never makes the PR eligible.

JEV receives only the factor classifications, the rubric version, and whether
integration tests exist and a high finding is unresolved. It does not receive
source code, file paths, finding text, or user identities.

## Run it

### 1. Inspect the request without sending it

```text
dotnet run --project adversarial-review/src/AdversarialReview.Cli -- assess-risk adversarial-review/config/risk-rubric.json adversarial-review/tests/fixtures/risk-signals.sample.json request.json --dry-run
```

This writes the exact JSON that would be sent. It reads no credential and makes
no network request.

### 2. Call JEV from your machine

Set `JEV_API_KEY` in your shell from your TypeSafe console; never pass it as an
argument. Then omit `--dry-run`:

```text
dotnet run --project adversarial-review/src/AdversarialReview.Cli -- assess-risk adversarial-review/config/risk-rubric.json adversarial-review/tests/fixtures/risk-signals.sample.json assessment.json
```

The output contains the factors, the assessment, and the decision. The command
exits `0` when assessed and `3` when the assessment is `unavailable` or
`invalid`. Do not commit the output file.

To try other inputs, copy the sample signals file and edit the counts. Every
field is required; a missing count is rejected rather than treated as zero.

### 3. Call JEV from GitHub Actions

1. In **Settings → Environments → `adversarial-review`**, add the environment
   secret `JEV_API_KEY` and the required reviewers.
2. After the [`jev-risk-smoke`](../.github/workflows/jev-risk-smoke.yml) workflow is
   on `main`, open **Actions → jev-risk-smoke → Run workflow**. GitHub only lists
   manually triggered workflows that exist on the default branch.
3. Approve the environment deployment. The job summary shows the result and the
   artifact contains the request and assessment.

The smoke test uses the synthetic sample signals, not values from a real PR.

### Verified result

On November 27, 2026, a local live call with the sample signals returned
`status: assessed`, `classification: low`, confidence `0.79`, probabilities
`low 0.86 / mid 0.13 / high 0.01`, answered by `jev-1.14.0`, using 657 input
and 40 output tokens. The smoke workflow has not yet run in Actions.

## Where configuration lives

| Setting | Location |
|---|---|
| `adversarial-review` environment with required reviewers (self-review allowed) | GitHub settings → Environments |
| `COPILOT_GITHUB_TOKEN` (fine-grained PAT with Copilot Requests) and `JEV_API_KEY` | GitHub settings → Environment secrets |
| **Allow auto-merge** | GitHub settings → General |
| Branch protection and required checks for `main` | GitHub settings → Branches |
| Ledger ruleset: prevent deletion/force-push and restrict writes while allowing the workflow | GitHub settings → Rules |
| Authorized actor, label, rounds, budgets, billing, model pool | [`config/review.json`](../adversarial-review/config/review.json) |
| Risk boundaries, JEV model, timeout | [`config/risk-rubric.json`](../adversarial-review/config/risk-rubric.json) |
| Reviewer prompt | [`.github/prompts/adversarial-review.prompt.md`](../.github/prompts/adversarial-review.prompt.md) |
| Trigger and job wiring | [`adversarial-review.yml`](../.github/workflows/adversarial-review.yml), [`pr-validation.yml`](../.github/workflows/pr-validation.yml) |

Secrets, environments, reviewers, and repository settings are configured on the
GitHub website. Policy values, prompts, and workflow logic are versioned in the
repository so every change is reviewed.

Restrict the `adversarial-review` environment's deployment branches to `main`;
the smoke workflow also rejects non-main refs. Configure at least one additional
authorized maintainer in `authorizedActors` when an appropriate person is
approved. Self-review is allowed for the environment in the pilot; this approval
is separate from the required human PR approval.

The approved budgets are 3 rounds, 60,000 input and 24,576 output tokens per
authorization (8,192 output per round), a 120 s timeout, 1 retry, USD 5 shared
across the rounds, and USD 20 per month. The separate Copilot smoke test allows
one greeting with 8,192 output tokens and a USD 5 session limit outside that ledger.
These are ceilings, not expected charges. GitHub bills
Copilot in AI credits at USD 0.01 each and the SDK reports nano-units of a credit,
so `copilotBilling` uses 1,000,000,000 nano-units per credit; USD 20 is 2,000 credits.
The ledger budgets Copilot usage only; JEV usage is recorded but JEV cost is
not included in those limits and must be monitored separately.

## How it runs

```mermaid
flowchart TD
    A[PR opened or updated] --> B[pr-validation on the PR head: build, tests, Roslyn, Semgrep, Ubuntu coverage]
    B -->|any failure| X[Blocked; no tokens spent]
    B -->|all green| C[allancascante applies adversarial-review:run]
    C --> D[Approve the adversarial-review environment]
    D --> E[Verify label event, current SHA, workflow parity, and CI evidence]
    E --> F[Up to 3 Copilot review rounds within budget]
    F --> G[Collect risk signals for the same SHA]
    G -->|inputs missing| J[adversarial-review:human-review]
    G --> H[JEV risk assessment]
    H -->|low, complete audit, no high finding| I[adversarial-review:low-risk and auto-merge]
    H -->|mid, high, unavailable, invalid, or blocked| J
    I --> K[Audit comment and JSON artifact]
    J --> K
```

Apply the label **after** the checks finish. The trusted
[workflow](../.github/workflows/adversarial-review.yml) fails if the newest
validation run for the head is incomplete or failed. To review a new commit,
remove and reapply the label.

The unfiltered SqlDom test gate requires at least 1,176 tests and rejects any
failure or skipped test. Additional tests may increase the total without
requiring a workflow change; maintainers should update the minimum as the
baseline grows. A count alone does not establish that the intended tests ran.

Auto-merge uses GitHub's auto-merge with a merge commit, bound to the evaluated
head SHA. Branch protection still applies, so GitHub merges only after the required
human approval and checks. A later run that is not eligible disables auto-merge.

Spend is stored in a SQLite ledger committed to the `adversarial-review-ledger`
branch after every run. Runs are serialized across all PRs. If a runner crashes
before the push, that run's spend record is lost; this is accepted for the pilot.
Protect the ledger branch against deletion, force pushes, and unauthorized writes,
while permitting the workflow to push. Until that is configured, deletion or
rewriting can bypass the monthly budget. GitHub keeps only one pending run in
this concurrency group: a newer pending run replaces an older one, and a run
waiting for environment approval occupies the group. Check Actions and reapply
the label after checks pass if a run was canceled before it started.

The workflow uses `GITHUB_TOKEN` for auto-merge. Confirm during the pilot whether
the resulting push triggers the expected `push` workflows; if it does not, use
an appropriately scoped GitHub App token after separately approving that change.

## How the signals are collected

Every signal comes from the evaluated head SHA. The trusted workflow never runs PR
code: values produced by running the code come from `pr-validation` artifacts,
which are verified against their SHA-bound manifests before use.
Those manifests establish integrity, not authenticity: PR-controlled validation
code can fabricate its outputs. Retain the required human review and branch
protection; these artifacts alone cannot establish that a PR is safe.

GitHub may return an empty `pull_requests` array for a validation run. In that
case, admission matches the run's source repository, branch, and SHA to the
current PR; all required artifact manifests must also name that PR and run before
inference. A nonempty association must match the PR and SHA. Since the manifests
can be produced by PR-controlled code, this fallback does not independently
authenticate which PR triggered the run; human approval remains essential.

Changes to `.github/`, `adversarial-review/`, `tools/`, `scripts/`,
build project/property/target/solution files, `global.json`, `NuGet.config`,
`.editorconfig`, and `.semgrep.yml` require human review regardless of the JEV
classification, except paths under `Test/`. Both old and new names of renamed
files are checked. The owner approved this exception for all changes under
`Test/`, including deletions and build files, for the pilot. Executable tests and
build files can alter or fabricate CI evidence, so this exception increases the
risk of misleading signals; required human PR approval remains in force.

| Signal | Source |
|---|---|
| Changed code lines | GitHub PR files API: additions plus deletions, excluding `*.md`, `docs/`, `release-notes/`, `Test/SqlDom/TestScripts/`, and `Test/SqlDom/Baselines*/` |
| Added-line coverage | Cobertura report from the Ubuntu parser test run, matched against the added lines in each file's patch |
| Adversarial findings | Unresolved low and medium findings from the review; high or critical findings set the separate blocker |
| New static-analysis warnings | Semgrep SARIF results and distinct Roslyn warnings in files the PR changed |
| Integration tests | Present when the PR adds or changes a parser round-trip script under `Test/SqlDom/TestScripts/` together with a baseline of the same name |

If coverage, analysis reports, the review rounds, or a needed patch are missing,
JEV is not called and the PR receives the human-review label.

### Known limitations

- Coverage comes only from the parser suite (`UTSqlScriptDom`). Changes limited to
  `adversarial-review/` have no instrumented lines, so coverage is `not-applicable`.
- Coverage excludes generated parser sources under `obj/`. If the report exceeds
  20 MiB it is dropped and the PR goes to human review.
- The validation workflow now tests the PR head commit instead of GitHub's merge
  result, so evidence and line numbers match the audited SHA. Require branches
  to be up to date before merging and retain required CI checks; this does not
  itself test the merge result.
- Grammar files are large; their review context can exceed the token budget, which
  ends the review as `budget-exceeded` and sends the PR to human review.

### Diagnosing a failed Copilot round

The audit comment, Actions summary, and `report.md` artifact may include a
`Provider diagnostic` in their limitations. `ModelLimits` means the configured
request exceeds discovered model limits before inference; `SessionSetup` or
`Transport` indicates an SDK setup or communication failure; `Timeout` indicates
the request timed out. `SessionAuthentication`, `SessionAuthorization`,
`SessionPolicy`, `SessionQuota`, `SessionBillingNotConfigured`,
`SessionRateLimit`, `SessionContextLimit`, and `SessionQuery` identify an
allowlisted session error category. A numeric HTTP status is included when
available. `SessionOther` and `NoFinalMessage` remain inconclusive.
`MissingUsage` and `Usage*` indicate that usage, billing, model identity, filtering,
or finish metadata could not be accepted.

The SDK's raw logs remain disabled: provider messages, prompts, raw responses,
credentials, request IDs, and arbitrary error strings are not published. Older
runs cannot be diagnosed retroactively with these categories. A failed round
does not establish whether a provider call was billed; reconcile external billing
and the retained reservation before authorizing a new run. These diagnostics do
not enable retries or change the fail-closed review and budget policies.

### Recovering a malformed Copilot reply

`malformed` means a reply was received but rejected. It need not be invalid JSON:
the findings may, for example, cite lines outside the admitted files. When the
`adversarial-review` environment has a valid RSA public certificate in
`COPILOT_SMOKE_RECIPIENT_CERT`, the workflow saves the validator's reason and
the reply (up to 2 MiB, with recognized credentials redacted) alongside the
run, attempt, PR, SHA, model and round in a separate CMS/AES-256-GCM artifact.
Only ciphertext is uploaded; no input prompt, review context, or SDK log is
collected by this capture. The private key stays off GitHub.

Download within **one day**. On a private machine with **OpenSSL 3 or newer**,
set `RUN_ID`, `ATTEMPT`, and `KEY_DIR` (the local directory containing `cert.pem`
and `key.pem` for that recipient), then run:

```bash
umask 077
dir=$(mktemp -d)
gh run download "$RUN_ID" -R cenfosoft/SqlScriptDOM \
  -n "malformed-response-$RUN_ID-$ATTEMPT" -D "$dir"
openssl cms -decrypt -inform DER -in "$dir/malformed-response.cms" \
  -recip "$KEY_DIR/cert.pem" -inkey "$KEY_DIR/key.pem" -out "$dir/diagnostic.json"
```

Inspect `reason` and `response` locally. Treat the response as untrusted text;
do not execute it or paste the decrypted file into Actions or a PR. Delete the
local copy after diagnosis. Renew the public certificate before it expires.
If the recipient is missing or unusable, or encryption fails, no plaintext
fallback is written: the rejection, accounting and no-retry behavior are unchanged.
Runs made before capture was enabled cannot be recovered.

### Future investigation: new warnings against the base commit

"New static-analysis warnings" is currently approximated as warnings reported in
files the PR changed on the head commit. A warning that already existed in a
changed file is counted, and a new warning caused in an unchanged file is not.
A precise count would run Roslyn and Semgrep on the base commit too and subtract
its results, at the cost of roughly doubling the static-analysis job. This was
deferred and should be revisited with real pilot data.

## Open decisions

- Calibration acceptance after pilot runs, and any rubric adjustments.
- Whether a confidence threshold or deterministic high-factor floor improves
  decisions; the pilot retains the agreed holistic JEV rule without either.

# Codex review and autofix loop

Every non-draft PR is reviewed by Codex, and the review's P0/P1 findings are fixed by Codex, in a
loop: review → autofix → push → review again. The workflow is
[`.github/workflows/codex-review.yml`](../../.github/workflows/codex-review.yml); the prompts and
output schemas are in [`.github/codex/`](../../.github/codex/). It replaces `claude-review.yml`
and the mandatory hand-run review before each push.

The loop never approves and never merges. Merging stays a human decision.

## What happens on a PR

1. **Trigger.** A PR is opened, reopened, marked ready, or gets a push. Draft PRs, fork PRs and
   Dependabot PRs are skipped (no secrets reach them; fork and Dependabot PRs need a human review).
2. **Review** (job `Codex review`). Codex reads the diff against the merge base with a read-only
   sandbox and no network, following `CLAUDE.md`. It returns findings as JSON with a priority:
   - P0: data loss, corrupt storage, security hole, crash or hang, broken public contract;
   - P1: a bug users or other components will hit, a violated `CLAUDE.md` rule, missing tests or
     conformance scenarios for changed behaviour;
   - P2: a real defect with low impact. Reported, never auto-fixed.
   No nits. An empty list is a normal result.
3. **Comment** (job `Post the review`). The findings are posted as one PR comment per reviewed
   commit, with links to the lines.
4. **Check** (job `No P0/P1 findings`). Red while the reviewed commit has P0/P1 findings. It is not
   a required check; it is the signal a human reads before merging.
5. **Autofix** (job `Codex autofix`), only when there are P0/P1 findings. Codex adjudicates each
   one: it fixes a real defect with the smallest change, or declines the finding with a reason.
   It may not touch `.github/` and does not bump versions.
6. **Push** (job `Push autofix`). The patch is committed as `github-actions[bot]` with the
   decisions in the message and a `Codex-Autofix-Round: N` trailer, a comment lists the
   decisions, and the commit is pushed to the PR branch. That push is an ordinary push: CI runs
   on it, and the loop starts again at step 2. The next review sees the decisions in the commit
   messages and does not re-raise a declined finding without new evidence.

The loop stops when:

- a review has no P0/P1 findings (the check goes green);
- the fixer declines every finding (no commit; the check stays red, a human decides);
- the PR already has `CODEX_AUTOFIX_MAX_ROUNDS` autofix commits (default 3). Reviews still run on
  later pushes, but autofix does not;
- someone pushes to the branch while a round runs (the newer push gets its own review);
- the PR is converted to draft.

Each review and each fix is one paid OpenAI API call. A push to a non-draft PR costs one review,
plus up to `CODEX_AUTOFIX_MAX_ROUNDS` fix-and-review pairs over the life of the PR.

## Working with it

- **Pull before you push again.** Autofix commits land on your branch. `git pull --rebase` before
  the next push; do not force-push over them unless you mean to drop them.
- **Read the decisions.** An autofix commit is a proposal that CI checked, not proof. A wrong fix
  is reverted like any commit; a wrongly declined finding is fixed by hand.
- **Open PRs as draft while work is in progress**, and mark them ready when they are done: each
  push to a ready PR buys a review.
- **Rerun a review** from the Actions tab ("Re-run all jobs" on the PR's run).
- **Stop the loop** on one PR by converting it to draft; turn autofix off for the repo by setting
  `CODEX_AUTOFIX_MAX_ROUNDS` to `0`.
- **A local review before pushing is optional.** `/code-review medium origin/master...HEAD` or the
  `codex` plugin are still there for a second look at a large or risky change.

## Security model

- Same-repository heads only, so the diff, PR text and commit messages come from people with
  write access. All PR-supplied values reach scripts through `env:`, never spliced into `run:`.
- Codex runs through `openai/codex-action` (pinned by commit) with the default `drop-sudo` safety
  strategy, which keeps `OPENAI_API_KEY` out of its reach, in a `:read-only` (review) or
  `:workspace` (fix) permission profile without network.
- The Codex jobs hold a read-only `GITHUB_TOKEN`. The push token lives only in the push job, which
  never sees the OpenAI key and runs nothing from the patch: it applies it, refuses any change
  under `.github/`, commits and pushes.

## Setup (repository admin)

These steps need admin rights on `SoftFx/Hierarchical-Sensor-Monitoring`. Without step 1 the
`Codex review` check fails on every non-draft PR with "OPENAI_API_KEY is not set". Without step 2
the review runs and autofix is reported as off.

1. **OpenAI API key.** At <https://platform.openai.com/api-keys> create a key for a project with
   access to the Codex models (a dedicated project makes spend easy to cap and see). Store it:

   ```powershell
   gh secret set OPENAI_API_KEY -R SoftFx/Hierarchical-Sensor-Monitoring
   ```

   `gh` asks for the value; do not put it on the command line.

2. **Push token for autofix.** A push made with the workflow's own `GITHUB_TOKEN` starts no other
   workflow, so neither CI nor the next review would run on the fix. Create a fine-grained
   personal access token at <https://github.com/settings/personal-access-tokens/new>, preferably
   on a machine account:
   - Resource owner: `SoftFx`; Repository access: only `Hierarchical-Sensor-Monitoring`;
   - Repository permissions: **Contents: Read and write**. Nothing else (in particular not
     Workflows), so the token cannot change CI;
   - an expiry you will remember to renew; if the organization requires approval of fine-grained
     tokens, approve it under SoftFx → Settings → Personal access tokens.

   ```powershell
   gh secret set CODEX_AUTOFIX_PUSH_TOKEN -R SoftFx/Hierarchical-Sensor-Monitoring
   ```

3. **Optional variables** (defaults in brackets):

   ```powershell
   gh variable set CODEX_AUTOFIX_MAX_ROUNDS -R SoftFx/Hierarchical-Sensor-Monitoring --body 3
   gh variable set CODEX_REVIEW_EFFORT -R SoftFx/Hierarchical-Sensor-Monitoring --body high
   gh variable set CODEX_REVIEW_MODEL -R SoftFx/Hierarchical-Sensor-Monitoring --body <model>
   ```

   `CODEX_REVIEW_MODEL` empty means the Codex CLI default model.

4. **After the merge**, `ANTHROPIC_API_KEY` is used by no workflow and can be deleted:

   ```powershell
   gh secret delete ANTHROPIC_API_KEY -R SoftFx/Hierarchical-Sensor-Monitoring
   ```

## Alternative not taken

The Codex GitHub integration (the ChatGPT Codex connector app, `@codex review`, "Automatic review"
in Codex settings) reviews PRs without an API key, billed to a ChatGPT plan. It was not chosen
because its findings are only a review comment: there is no documented way to drive an autofix
from it, to bound the rounds, or to make the result a check. It can still be enabled next to this
workflow for an extra opinion.

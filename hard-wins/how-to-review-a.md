---
status: accepted
sources:
  - claude:f6dc42f2-213b-4a24-b2b5-53fa15934641
  - CachingProxy/src/KeyLocks.cs@branch:derigel/MRI-6098-no-self-redirect-for-non-oci
  - CachingProxy/src/S3CachingMiddleware.cs@branch:derigel/MRI-6098-no-self-redirect-for-non-oci
  - claude:17d4d4b3-2c92-4533-afd6-cdc592becec7
  - CachingProxy/appsettings.json@branch:derigel/MRI-6135-zipball-profile
  - CachingProxy/src/CachingProfile.cs@branch:derigel/MRI-6135-zipball-profile
  - CachingProxy/src/RemoteProxy.cs@branch:derigel/MRI-6135-zipball-profile
added: 2026-12-10
procedure: true
helpful: 1
---

# How to review a pull request on artifacts-caching-proxy

## Situation

Triggered automation (Air Automations) spawns an agent in a fresh cloned checkout of github.com/jetbrains/artifacts-caching-proxy, with the PR number in the task. No human reviews the output. The gh CLI is available and can read PR comments/diffs and submit reviews. The checkout is at /workspaces/artifacts-caching-proxy (shell cwd can reset, so use absolute paths). The .NET SDK is NOT installed in this environment: `which dotnet` finds nothing and ~/.dotnet is absent, so the C# test suite cannot be run here unless the SDK is installed first. The checkout may have only a shallow history, so origin/master may need to be fetched. $AIR_ARTIFACTS_DIR is set for writing summaries.

## Tried

- `git log --oneline -3 && git diff HEAD~1 --stat && gh pr view 32 --comments` failed with `fatal: ambiguous argument 'HEAD~1': unknown revision or path not in the working tree.` The history was too shallow for HEAD~1; use origin/master instead.
- `timeout 550 dotnet test CachingProxyTests --filter "FullyQualifiedName~CachingProfileTest"` failed with `timeout: failed to execute process: No such file or directory (os error 2)`. The .NET SDK is absent; `which dotnet` and `ls ~/.dotnet` returned nothing.
- `~/.dotnet/dotnet --version` after dotnet-install.sh aborted with `Couldn't find a valid ICU package installed on the system.` (exit 134). The ICU library was missing; installing it fixed the SDK.
- A `cd` into the checkout reset the shell cwd between calls; use absolute paths.

## What worked

1. Fetch the base: `git fetch --depth=50 origin master`. Then diff the PR: `gh pr diff <N>` or `git diff origin/master...HEAD --stat` and `git diff origin/master...HEAD -- CachingProxy/src`.
2. Read PR context: `gh pr view <N> --comments` and `gh pr view <N> --json title,body,state,comments,reviews`. Read the earlier related PR's inline review comments with `gh api repos/JetBrains/artifacts-caching-proxy/pulls/<M>/comments --jq '.[] | {path,line,body,user:.user.login,in_reply_to_id}'`. Previously-raised blocking comments on a related PR often carry over into the new PR's config, so check whether the fix is already present.
3. Read the surrounding code: `cat -n <file> | sed -n <a>,<b>p` in changed files, and grep for changed symbols. Profile rules live in CachingProxy/appsettings.json (the "github" profile) and are matched by CachingProfile.cs (`Match`, `IsMatch` using a compiled Regex). The test copy of the patterns is in the test project's `GithubProfile()` and must mirror appsettings.json.
4. Verify regex changes without the SDK: run the candidate pattern with `python3 -I -c` against a list of paths (tags, 40-char SHAs, version refs like v1.2.3 and 1.2.3-rc1, branches like main and 6.1.x, refs/heads/main, bare paths with no ref) and check each classifies as intended (cached forever vs revalidated).
5. If the C# tests are needed: install ICU and the SDK once: `sudo apt-get update -q && sudo apt-get install -y -q libicu-dev`, then `curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/di.sh && bash /tmp/di.sh --version <sdk version from global.json>`. Run `~/.dotnet/dotnet test CachingProxyTests` (about 2m 39s for the full suite; filter output with `grep -E "Passed!|Failed!|error"`). Only do this when the SDK is present or can be installed.
6. To test a suspicion, add a temporary test to a copy of the test file, run it, and restore the original from the copy. Check `git status --short` afterwards.
7. Submit a review: `gh pr review <N> --approve --body "..."` (or `--request-changes`), or post via `gh api` with a JSON body setting commit_id to the PR head sha, event to APPROVE or REQUEST_CHANGES, and body plus inline comments. The response contains html_url of the review.
8. Write any summary file to $AIR_ARTIFACTS_DIR (cd there first with an absolute path). Leave no commits on the branch and remove temporary test edits before ending.
9. If the SDK cannot be run, say so in the review summary and base the verdict on the diff, regex checks and PR comments.

## Cost

About 20 tool calls for the full review in the earlier run: three failed (HEAD~1 diff, dotnet install before ICU was present, and one cwd reset), plus the failed dotnet test call in the later run because the SDK was absent. The ICU install and the 2m39s test run were the slow parts; skipping the SDK avoids both.

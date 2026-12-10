---
status: proposed
sources:
  - claude:f6dc42f2-213b-4a24-b2b5-53fa15934641
  - CachingProxy/src/KeyLocks.cs@branch:derigel/MRI-6098-no-self-redirect-for-non-oci
  - CachingProxy/src/S3CachingMiddleware.cs@branch:derigel/MRI-6098-no-self-redirect-for-non-oci
added: 2026-12-10
procedure: true
---

# How to review a pull request on artifacts-caching-proxy

## Situation

Triggered automation (Air Automations) spawns an agent in a fresh cloned checkout of github.com/jetbrains/artifacts-caching-proxy, on a branch that is not master, with the PR number in the task. No human reviews the output. The gh CLI is available and can read PR comments and submit reviews. The .NET SDK is not preinstalled; ~/.dotnet/dotnet may exist from an earlier install. The checkout may have only a shallow history, so origin/master may need to be fetched. Shell cwd can reset between calls, so use absolute paths.

## Tried

- `git log --oneline -3 && git diff HEAD~1 --stat && gh pr view 32 --comments` failed with `fatal: ambiguous argument 'HEAD~1': unknown revision or path not in the working tree.` The history was too shallow for HEAD~1; use origin/master instead.
- `~/.dotnet/dotnet --version` after dotnet-install.sh aborted with `Couldn't find a valid ICU package installed on the system.` (exit 134). The ICU library was missing; installing it fixed the SDK.

## What worked

1. Fetch the base: `git fetch --depth=50 origin master`. Then diff the PR against it: `git diff origin/master...HEAD --stat` and `git diff origin/master...HEAD -- CachingProxy/src`.
2. Read PR context: `gh pr view <N> --json comments,reviews`. This returned empty comments and reviews for PR 32.
3. Read the surrounding code with `cat -n <file> | sed -n <a>,<b>p` in the changed files (KeyLocks.cs, S3CachingMiddleware.cs, CachingProxy.cs, RemoteProxy.cs), and grep for the changed symbols.
4. Set up .NET once: `sudo apt-get update -q && sudo apt-get install -y -q libicu-dev`, then install the SDK named in global.json with `curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/di.sh && bash /tmp/di.sh --version <sdk version>`. Check with `~/.dotnet/dotnet --version`.
5. Run the tests: `~/.dotnet/dotnet test CachingProxyTests`. It took about 2m 39s and the output reported `Passed! - Failed: 0, Passed: 737`. Filter the output with `grep -E "Passed!|Failed!|error"`.
6. To test a suspicion, add a temporary test to a copy of the test file, run it, and then restore the original file from the copy. Check `git status --short` afterwards.
7. Submit a review through the GitHub API with a JSON body that sets commit_id to the PR head sha, event to APPROVE or REQUEST_CHANGES, and the body text plus inline comments. Post the review with gh api. The response is the review URL.
8. Write any summary to $AIR_ARTIFACTS_DIR (cd there first, since the shell cwd can reset).
9. Leave no commits on the branch and remove any temporary test edits before ending.

## Cost

About 20 tool calls. Three were failed: the HEAD~1 diff, the dotnet install before ICU was present, and one cwd reset. The ICU install and the 2m39s test run were the slow parts.

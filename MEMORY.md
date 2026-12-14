# Memory

## Index
- [[hard-wins/how-to-review-a]] How to review a pull request on artifacts-caching-proxy: 1. Fetch the base: `git fetch --depth=50 origin master`. Then diff the PR: `gh pr diff <N>` or `git diff origin/master...HEAD --stat` and `git diff origin/master...HEAD -- CachingProxy/src`. 2. Read PR context: `gh pr view <N> --comments` and 

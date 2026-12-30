#!/usr/bin/env bash
# Tests scripts/sync-github.sh on throwaway repositories: a "GitLab" one and a bare "GitHub" one.
set -euo pipefail
script=$(cd "$(dirname "$0")/.." && pwd)/scripts/sync-github.sh
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
unset GITHUB_TOKEN DRY_RUN
export GITHUB_REMOTE=$tmp/github.git GIT_CONFIG_GLOBAL=$tmp/config
git config --global user.name Private; git config --global user.email private@example.invalid
git config --global init.defaultBranch main; git config --global advice.detachedHead false

check() { if [ "$2" = "$3" ]; then echo "ok: $1"; else printf 'FAILED: %s\n  expected: %s\n  got:      %s\n' "$1" "$2" "$3"; exit 1; fi; }
hub() { git -C "$GITHUB_REMOTE" "$@"; }
commit() { git add -A; git commit -qm "$1"; }
merge() { git checkout -q main; git merge -q --no-ff -m "Merge branch '$1' into 'main'" "$1"; }
sync() { "$script" 2>"$tmp/log" || { cat "$tmp/log" >&2; return 1; }; }

git init -q "$tmp/gitlab"; cd "$tmp/gitlab"
printf 'a\n' > a; printf 'b\n' > b; commit "old private history"
old=$(git rev-parse --short HEAD)
# GitHub: a hand-made copy with its own manifest, then a manifest update on top.
git init -q --bare "$GITHUB_REMOTE"; git clone -q "$GITHUB_REMOTE" "$tmp/seed" 2>/dev/null
( cd "$tmp/seed"; cp ../gitlab/a ../gitlab/b .; echo 1 > manifest.json
  commit "X-Ray for Jellyfin: source snapshot (GitLab main $old, X-Ray 1.0.0.0)"
  echo 2 > manifest.json; commit "Update plugin manifest"; git push -q origin HEAD:main )

check "nothing new: names the commit with the source" "$(hub rev-parse main~1)" "$(sync)"

# Two branches from the same main, so the second one starts from an older main when it merges.
git checkout -qb one; echo a2 > a; commit "Change a"; git rm -q b; commit "Remove b

Fixes #3, see #4.

Co-Authored-By: Someone <s@example.invalid>"
git checkout -qb two main; echo c > c; commit "Add c"; echo d > d; commit "Add d"
merge one; merge two
before=$(hub rev-parse main)
DRY_RUN=1 sync >/dev/null; check "a dry run pushes nothing" "$before" "$(hub rev-parse main)"
out=$(sync)
check "prints the new GitHub main" "$(hub rev-parse main)" "$out"
check "real messages, no merge commits" "Change a|Remove b|Add c|Add d|" "$(hub log --reverse --format=%s "$before..main" | tr '\n' '|')"
check "files as on GitLab, plus the manifest" "a c d manifest.json " "$(hub ls-tree --name-only main | tr '\n' ' ')"
check "the manifest is GitHub's" 2 "$(hub show main:manifest.json)"
check "a branch from an older main undoes nothing" a2 "$(hub show main~1:a)"
check "closing words don't reach GitHub's issues" "Fixes GitLab #3, see #4." "$(hub log -1 --format=%b main~2 | head -1)"
check "trailers stay in one block" 2 "$(hub log -1 --format='%(trailers:only)' main~2 | grep -c :)"
check "private addresses stay private" "" "$(hub log --format='%an %ae %cn %ce' "$before..main" | grep -i private || true)"
check "old history stays private" "" "$(hub log --format=%s main | grep 'old private' || true)"
check "run again: nothing to do" "$out" "$(sync)"

git checkout -q main~1; check "an older pipeline names its own commit" "$(hub rev-parse main~2)" "$(sync)"; git checkout -q main

# Two changes to one line: the merge was resolved by hand, so the commits don't replay one by one.
git checkout -qb three; echo x > a; commit "a is x"; echo y > a; commit "a is y"
git checkout -q main; echo z > a; commit "a is z"
git merge -q three >/dev/null 2>&1 || true; echo yz > a; git add a; git commit -qm "Merge branch 'three' into 'main'"
before=$(hub rev-parse main); sync >/dev/null
check "a conflicting merge is sent as one commit" "a is z|a is x|" "$(hub log --reverse --format=%s "$before..main" | tr '\n' '|')"
check "with every message" 1 "$(hub log -1 --format=%B main | grep -c 'a is y')"
check "and the merged files" yz "$(hub show main:a)"

# A branch sent squashed before its merge: only what came after is sent, and nothing twice.
squash() { # the branch's files plus GitHub's manifest, as one commit naming the branch's last commit
  ( cd "$tmp/seed"; git fetch -q origin main; git reset -q --hard FETCH_HEAD; git rm -rq --ignore-unmatch . ; git -C ../gitlab archive HEAD | tar -xf -; git checkout -q FETCH_HEAD -- manifest.json
    commit "Squashed

GitLab-Commit: $(git -C ../gitlab rev-parse HEAD)"; git push -q origin HEAD:main ); }
git checkout -qb four; echo f > f; commit "Add f"; echo g > g; commit "Add g"; squash
before=$(hub rev-parse main); merge four
check "a squashed branch is not sent again" "$before" "$(sync)"
check "and GitHub stays as it is" "$before" "$(hub rev-parse main)"
git checkout -qb five; echo h > h; commit "Add h"; squash; echo i > i; commit "Add i"
before=$(hub rev-parse main); merge five; sync >/dev/null
check "what came after the squash is sent" "Add i|" "$(hub log --reverse --format=%s "$before..main" | tr '\n' '|')"
check "with the merged files" "a c d f g h i manifest.json " "$(hub ls-tree --name-only main | tr '\n' ' ')"

# Someone changed GitHub directly.
( cd "$tmp/seed"; git pull -q origin main 2>/dev/null || git reset -q --hard FETCH_HEAD; echo hub > a; commit "Edited on GitHub"; git push -q origin HEAD:main )
echo e > e; commit "Add e"; before=$(hub rev-parse main)
if "$script" >/dev/null 2>"$tmp/log"; then echo "FAILED: overwrote a change made on GitHub"; exit 1; fi
check "a change made on GitHub stops it" 1 "$(grep -c 'not on GitLab' "$tmp/log")"
check "and stays" "$before" "$(hub rev-parse main)"
echo "All sync-github tests passed."

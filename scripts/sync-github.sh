#!/usr/bin/env bash
# Sends what is new on GitLab main to the public GitHub copy, commit by commit with the real
# messages. CI runs it before Publish.cs, so a release tag points at the source it was built from.
# Prints the GitHub commit that holds HEAD's source (everything else goes to stderr).
#
#   scripts/sync-github.sh              (CI: needs GITHUB_TOKEN and the full history, GIT_DEPTH 0)
#   DRY_RUN=1 scripts/sync-github.sh    (makes the commits locally, pushes nothing)
#
# The commits are replayed, not pushed as they are: GitLab's older history must not become public.
# Each replayed commit ends in "GitLab-Commit: <sha>", which is where the next run picks up.
# Merge commits are left out; the last commit of a merge gets exactly the merged files.
# Work sent by hand before its merge, squashed, ends in the same line with the branch's last commit:
# the merge then only sends what came after it.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
REMOTE=${GITHUB_REMOTE:-https://github.com/ahass-thedev/Jellyfin-Xray.git}
GITHUB_ONLY=(manifest.json .gitattributes) # live on GitHub only: kept as they are there
# The public identity for every commit: GitLab's own addresses stay private.
export GIT_AUTHOR_NAME=Ahmed GIT_AUTHOR_EMAIL=achmadoo@outlook.com
export GIT_COMMITTER_NAME=$GIT_AUTHOR_NAME GIT_COMMITTER_EMAIL=$GIT_AUTHOR_EMAIL

say() { echo "$*" >&2; }
die() { say "sync-github: $*"; exit 1; }

if [ -n "${GITHUB_TOKEN:-}" ]; then # through the environment, so it is in no command line or URL
  export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.https://github.com/.extraheader
  GIT_CONFIG_VALUE_0="Authorization: Basic $(printf 'x-access-token:%s' "$GITHUB_TOKEN" | base64 | tr -d '\n')"
  export GIT_CONFIG_VALUE_0
fi
export GIT_TERMINAL_PROMPT=0
[ "$(git rev-parse --is-shallow-repository)" = false ] || die "needs the full history (GIT_DEPTH: 0)."

work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
head=$(git rev-parse HEAD)
git fetch -q --no-tags "$REMOTE" "+refs/heads/main:refs/github-sync/main"
start=$(git rev-parse refs/github-sync/main)
tip=$start

# The GitLab commit a GitHub commit holds: our trailer, or the title of the older hand-made copies.
gitlab_sha() {
  git log -1 --format=%B "$1" | sed -nE \
    -e 's/^GitLab-Commit: ([0-9a-f]{40})$/\1/p' \
    -e 's/^X-Ray for Jellyfin: source snapshot \(GitLab main ([0-9a-f]{7,40}),.*/\1/p' | tail -1
}

last='' last_github=''
for c in $(git rev-list --first-parent -n 200 "$start"); do
  sha=$(gitlab_sha "$c")
  if [ -n "$sha" ]; then last=$sha last_github=$c; break; fi
done
[ -n "$last" ] || die "found no synced commit in the last 200 on GitHub main."
last=$(git rev-parse --verify -q "$last^{commit}") || die "GitHub holds GitLab commit $last, which is not in this repository."

# The files of GitLab commit $1, plus the GitHub-only ones.
public_tree() {
  local index="$work/index" f entry
  rm -f "$index"
  GIT_INDEX_FILE=$index git read-tree "$1"
  for f in "${GITHUB_ONLY[@]}"; do
    entry=$(git ls-tree "$start" -- "$f")
    [ -z "$entry" ] || printf '%s\n' "$entry" | GIT_INDEX_FILE=$index git update-index --index-info
  done
  GIT_INDEX_FILE=$index git write-tree
}

# The message of GitLab commit $1. "Fixes #3" means GitLab's issue 3: on GitHub it would close another.
message() {
  git log -1 --format=%B "$1" | sed -E 's/(^|[^[:alnum:]])(([Cc]lose|[Ff]ix|[Rr]esolve)([sd]|e[sd])?:?) +#([0-9]+)/\1\2 GitLab #\5/g'
}

# Adds a commit on top of $tip: files $1, dated as GitLab commit $2, message from $work/message.
# $3 is the GitLab main commit it now holds, empty for a commit in the middle of a merge.
add() {
  git stripspace < "$work/message" > "$work/final"
  [ -z "$3" ] || git interpret-trailers --in-place --trailer "GitLab-Commit: $3" "$work/final"
  tip=$(GIT_AUTHOR_DATE=$(git log -1 --format=%aI "$2") git commit-tree "$1" -p "$tip" -F "$work/final")
  say "  $(git log -1 --format='%h %s' "$tip")"
}

if git merge-base --is-ancestor "$head" "$last"; then
  say "GitHub already has the source of $(git rev-parse --short "$head")."
  # An older pipeline run again: name the commit that holds it, not a newer one.
  if [ "$head" != "$last" ]; then
    last_github=$(git log --first-parent -1 --format=%H --fixed-strings --grep "GitLab-Commit: $head" "$start")
    [ -n "$last_github" ] || die "GitHub is ahead of $head and has no commit for it."
  fi
  echo "$last_github"
  exit 0
fi
git merge-base --is-ancestor "$last" "$head" || die "GitLab main no longer contains $last, the last commit sent to GitHub."

# A change made on GitHub itself would be undone here without a word: stop instead.
if [ "$(public_tree "$last")" != "$(git rev-parse "$start^{tree}")" ]; then
  git diff --stat "$(public_tree "$last")" "$start" >&2
  die "GitHub main has changes that are not on GitLab (above). Bring them to GitLab, or undo them on GitHub, then run this again."
fi

say "Sending $(git rev-parse --short "$last")..$(git rev-parse --short "$head") to GitHub:"
for m in $(git rev-list --reverse --first-parent "$last..$head"); do
  tree=$(public_tree "$m")
  commits=("$m")
  if git rev-parse -q --verify "$m^2" >/dev/null; then
    commits=()
    for c in $(git rev-list --reverse --topo-order --no-merges "$m^1..$m" "^$last"); do commits+=("$c"); done
    if [ ${#commits[@]} -eq 0 ]; then
      [ "$tree" != "$(git rev-parse "$tip^{tree}")" ] || continue # all of it is there already
      commits=("$m")
    fi
  fi
  count=${#commits[@]} before=$tip clean=yes
  for ((i = 0; i < count - 1; i++)); do
    c=${commits[i]}
    # The change alone, on top of what GitHub has: the branch may have started from an older main.
    if ! t=$(git merge-tree --write-tree --merge-base="$c^" "$tip" "$c" 2>/dev/null); then clean=no; break; fi
    message "$c" > "$work/message"
    add "$t" "$c" ""
  done
  final=${commits[count - 1]}
  if [ $clean = yes ]; then
    message "$final" > "$work/message"
  else
    say "  (the commits of $(git rev-parse --short "$m") don't apply one by one: sent as one commit)"
    tip=$before
    for c in "${commits[@]}"; do message "$c"; echo; done > "$work/message"
  fi
  add "$tree" "$final" "$m"
done
[ "$(git rev-parse "$tip^{tree}")" = "$(public_tree "$head")" ] || die "the result differs from GitLab main; nothing was pushed."

if [ "${DRY_RUN:-}" = 1 ]; then
  say "[dry run] Nothing pushed."
else
  git push -q "$REMOTE" "$tip:refs/heads/main" >&2 # never forced: a change made meanwhile fails it
  say "GitHub main is now $(git rev-parse --short "$tip")."
fi
echo "$tip"

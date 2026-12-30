#!/bin/sh
# git-worktree-hardlink: provisions selected Git-ignored files in linked worktrees as filesystem hard links.
#
# POSIX sh, because the installed copy runs from Git's post-checkout hook with nothing but Git and its shell.
# File contents are never read, compared or printed. Links are verified by file identity (-ef).
#
# Exit codes: 0 done, 1 failed or incomplete, 2 usage, 3 confirmation required and nothing changed.
set -u

name=git-worktree-hardlink
key=localworktree.linkFile
begin="# >>> $name >>>"
end="# <<< $name <<<"
newline='
'
# The first lines of a hook that this script created. An uninstall deletes only such a hook, never one that was there before.
created_hook="#!/bin/sh
# Created by $name."

usage() {
  cat >&2 <<USAGE
usage: worktree-hardlink.sh status
       worktree-hardlink.sh preview (--file=<path> | --match=<pattern> | --exclude=<pattern>)...
       worktree-hardlink.sh add [--confirm] (--file=<path> | --match=<pattern> | --exclude=<pattern>)...
       worktree-hardlink.sh uninstall [--confirm]
Paths are relative to the repository root and use forward slashes. A pattern covers one directory; ** or
<directory>/** covers everything below. --exclude removes a name at any depth, or a path, from every --match.
USAGE
  exit 2
}

say() { printf '%s\n' "$*"; }
die() { printf '%s: %s\n' "$name" "$*" >&2; exit 1; }

# The block that Git's hook runs. Git passes an all-zero old commit, of either hash length, only for an initial checkout, so
# ordinary branch and file checkouts end at the pattern and start no process. It never changes the exit status of the checkout.
hook_block() {
  cat <<BLOCK
$begin
case \${1:-x}/\${3:-} in
  *[!0]*/*) ;;
  */1)
    (
      hardlink=\$(git rev-parse --git-common-dir)/$name.sh
      if [ -f "\$hardlink" ]; then sh "\$hardlink" hook; fi
    ) || :
    ;;
esac
$end
BLOCK
}

# ---- Repository and path checks ----

# Whether $1 is the root of an available checkout of this repository.
is_checkout() {
  [ -d "$1" ] || return 1
  locations=$(git -C "$1" rev-parse --path-format=absolute --show-toplevel --git-common-dir 2>/dev/null) || return 1
  [ "${locations%%"$newline"*}" -ef "$1" ] && [ "${locations#*"$newline"}" -ef "$common" ]
}

find_primary() {
  primary=$(git worktree list --porcelain)
  primary=${primary%%"$newline"*}
  primary=${primary#worktree }
  is_checkout "$primary" || die "no primary checkout was found; bare repositories and separate Git directories are not supported"
}

linked_worktrees() { git worktree list --porcelain | sed -n '2,$s/^worktree //p'; }

configured_files() { git -C "$primary" config --local --get-all "$key"; }

# Accepts only a plain relative path: no traversal, drive, stream, backslash, Git directory or name that Git has to quote.
valid_path() {
  case $1 in
    '' | /* | */ | *//* | *:* | *\\* | \"* | *"$newline"*) return 1 ;;
  esac
  case /$1/ in
    */./* | */../* | */.[gG][iI][tT]/*) return 1 ;;
  esac
}

# Whether the parents of $2 that exist below $1 are real directories in exactly that place. Git resolves the location, because the
# shell's link test misses some Windows reparse points, such as a junction to a volume path. $verified avoids repeated questions.
verified=$newline
plain_parents() {
  directory=$2
  while :; do
    case $directory in */*) directory=${directory%/*} ;; *) return 0 ;; esac
    if [ -e "$1/$directory" ] || [ -L "$1/$directory" ]; then break; fi
  done
  case $verified in *"$newline$1/$directory$newline"*) return 0 ;; esac
  location=$(git -C "$1/$directory" rev-parse --show-toplevel --show-prefix 2>/dev/null) || return 1
  [ "${location%%"$newline"*}" -ef "$1" ] && [ "${location#*"$newline"}" = "$directory/" ] || return 1
  # Git answers no question about a path below a submodule. One that is not initialized is an empty directory with an index entry.
  if [ -e "$1/.gitmodules" ] && git -C "$1" rev-parse --quiet --verify ":0:$directory" >/dev/null 2>&1; then return 1; fi
  verified=$verified$1/$directory$newline
}

plain_file() { [ -f "$1/$2" ] && [ ! -L "$1/$2" ] && plain_parents "$1" "$2"; }

same_file() { [ ! -L "$2" ] && [ "$1" -ef "$2" ]; }

# ---- Selection ----

# Lists the ignored files that match pathspec $1, without those that match a pathspec in the lines of $2.
list_ignored() (
  IFS=$newline
  set -f
  # shellcheck disable=SC2086
  git -C "$primary" -c core.quotePath=false ls-files --others --ignored --exclude-standard -- "$1" $2
)

# Prints each line of $2 once, unless $1 already has it.
new_lines() { printf '%s\n' "$1" '' "$2" | awk '$0 == "" { new = 1; next } new && !($0 in seen) { print } { seen[$0] }'; }

# Resolves the selection arguments to explicit paths in $selected. Any unusable selection stops the command.
resolve() {
  selected=
  confirm=
  requested=
  excludes=
  for argument; do
    case $argument in
      --confirm) confirm=1 ;;
      --file=* | --match=*) requested=1 ;;
      --exclude=*)
        pattern=${argument#--exclude=}
        pattern=${pattern#./}
        pattern=${pattern%/}
        valid_path "$pattern" || die "not a plain pattern below the repository root: $pattern"
        case $pattern in */*) ;; *) pattern="**/$pattern" ;; esac
        # Any letter case, because an exclusion that misses would link more than was asked for.
        excludes="$excludes$newline:(exclude,glob,icase)$pattern$newline:(exclude,glob,icase)$pattern/**"
        ;;
      *) usage ;;
    esac
  done
  [ -n "$requested" ] || usage
  for argument; do
    case $argument in
      --file=*)
        path=${argument#--file=}
        path=${path#./}
        valid_path "$path" || die "not a plain path below the repository root: $path"
        [ -e "$primary/$path" ] || [ -L "$primary/$path" ] || die "not found in the primary checkout $primary: $path"
        plain_file "$primary" "$path" || die "not a regular file, or reached through a link: $path"
        # An exact match also rejects a different spelling on a case-insensitive filesystem.
        [ "$(list_ignored ":(literal)$path" '')" = "$path" ] || die "tracked, not ignored by Git, or spelled differently on disk: $path"
        selected=$selected$path$newline
        ;;
      --match=*)
        pattern=${argument#--match=}
        pattern=${pattern#./}
        valid_path "$pattern" || die "not a plain pattern below the repository root: $pattern"
        case $pattern in */*) parent=${pattern%/*} ;; *) parent= ;; esac
        case $parent/${pattern##*/} in
          *[*?[]*/*) die "wildcards belong in the last segment only: $pattern" ;;
          */'**') ;;
          *'**'*) die "** selects everything below a directory and stands alone: $pattern" ;;
        esac
        matched=
        while IFS= read -r path; do
          [ -n "$path" ] || continue
          # Git matches everything below a directory that a pattern names; only ** asks for that.
          case $path in */*) directory=${path%/*} ;; *) directory= ;; esac
          [ "${pattern##*/}" = '**' ] || [ "$directory" = "$parent" ] || continue
          if valid_path "$path" && plain_file "$primary" "$path"; then
            matched=1
            selected=$selected$path$newline
          else
            say "excluded     $path - not a regular file with a plain path"
          fi
        done <<MATCHES
$(list_ignored ":(glob)$pattern" "$excludes")
MATCHES
        [ -n "$matched" ] || die "no eligible ignored file matches: $pattern"
        ;;
    esac
  done
}

# ---- Hook inspection ----

regular_hook() { [ -f "$1" ] && [ ! -L "$1" ]; }

# Whether $1 holds the managed block: 0 exactly as written, 1 not at all, 2 changed by someone else.
holds_block() {
  regular_hook "$1" && grep -Fq -e "$begin" -e "$end" "$1" || return 1
  [ "$(sed -n "/^$begin\$/,/^$end\$/p" "$1")" = "$(hook_block)" ] && [ "$(grep -Fc -e "$begin" -e "$end" "$1")" = 2 ] || return 2
}

# head and tail keep every other byte; sed in Git for Windows would drop the carriage returns of a CRLF hook.
without_block() {
  first=$(grep -Fn -e "$begin" "$1")
  last=$(grep -Fn -e "$end" "$1")
  if [ "${first%%:*}" -gt 1 ]; then head -n "$((${first%%:*} - 1))" "$1"; fi
  tail -n "+$((${last%%:*} + 1))" "$1"
}

only_block() { [ "$(without_block "$1")" = "$created_hook" ]; }

in_work_tree() { [ "$(git -C "$1" rev-parse --is-inside-work-tree 2>/dev/null)" = true ]; }

# Whether hooks directory $1 is not this repository's own, so that other repositories may use it. Git resolves the location,
# because the default directory can itself be a link or junction to a shared one.
shared_directory() {
  [ "$1" -ef "$common/hooks" ] || return 0
  location=$(git -C "$1" rev-parse --path-format=absolute --git-common-dir 2>/dev/null) || return 0
  ! [ "$location" -ef "$common" ]
}

# Recognizes the block in executable hook $1 of a hooks directory that the user maintains and this script never changes.
find_maintained_block() { if holds_block "$1" && [ -x "$1" ]; then hook_state=maintained; fi; }

# Sets $hooks, $hook, $external and $hook_state (installed, maintained, absent, foreign or blocked) with $hook_note. $effective is
# the hooks directory of the primary checkout, also when core.hooksPath is relative.
inspect_hook() {
  external=
  hook_note=
  hook_state=blocked
  hooks=$common/hooks
  effective=$hooks
  if configured=$(git -C "$primary" config --type=path --get core.hooksPath); then
    hooks=$configured
    effective=$hooks
    case $configured in
      /* | [A-Za-z]:[/\\]*) ;;
      *)
        effective=$primary/$hooks
        hook=$hooks/post-checkout
        hook_note="core.hooksPath is relative and resolves inside each worktree"
        find_maintained_block "$effective/post-checkout"
        # An uninstall removes the block from the repository's own directory, whichever way that is configured.
        if [ "$hook_state" = maintained ] && [ "$effective" -ef "$common/hooks" ]; then hook_state=installed; fi
        return
        ;;
    esac
    [ "$hooks" -ef "$common/hooks" ] || external=1
  fi
  if [ -d "$hooks" ] && shared_directory "$hooks"; then external=1; fi
  hook=$hooks/post-checkout
  if [ -n "$external" ] && [ ! -d "$hooks" ]; then
    hook_note="core.hooksPath is not an existing directory"
  elif [ -d "$hooks" ] && in_work_tree "$hooks"; then
    hook_note="the hooks directory is inside a working tree"
    find_maintained_block "$hook"
  elif [ -L "$hook" ]; then
    hook_note="the post-checkout hook is a link"
  elif [ ! -e "$hook" ]; then
    hook_state=absent
  elif [ ! -f "$hook" ]; then
    hook_note="post-checkout is not a regular file"
  else
    holds_block "$hook"
    case $? in
      0) if [ -x "$hook" ]; then hook_state=installed; else hook_note="the post-checkout hook is not executable, so Git ignores it"; fi ;;
      2) hook_note="the managed block in the post-checkout hook was changed" ;;
      *)
        if [ ! -x "$hook" ]; then
          hook_note="a post-checkout hook exists but is not executable; enabling it would also enable its other commands"
        elif head -n 1 "$hook" | grep -Eq '^#!.*[/ ](ba|da|k|z)?sh([[:space:]]|$)'; then
          hook_state=foreign
        else
          hook_note="the existing post-checkout hook is not a shell script"
        fi
        ;;
    esac
  fi
}

describe_hook() {
  case $hook_state in
    installed) say "hook         installed in $hook${hook_note:+; $hook_note}" ;;
    maintained) say "hook         active through the block that you maintain in $hook, unless an earlier line ends that hook; $hook_note" ;;
    absent) say "hook         not installed; it belongs in $hook" ;;
    foreign) say "hook         not installed; $hook holds another integration" ;;
    blocked) say "hook         not active: $hook_note ($hook)" ;;
  esac
  if [ -n "$external" ]; then say "             this hooks directory is outside the repository, so other repositories may share it"; fi
  # Git runs the hook that is configured for the checkout in which "git worktree add" is started.
  if [ "$(git -C "$primary" config --type=bool --get extensions.worktreeConfig)" = true ]; then
    while IFS= read -r worktree; do
      if [ -n "$worktree" ] && is_checkout "$worktree" && [ "$(git -C "$worktree" config --type=path --get core.hooksPath)" != "$configured" ] &&
        ! [ "$(git -C "$worktree" rev-parse --path-format=absolute --git-path hooks)" -ef "$effective" ]; then
        say "             not used by worktrees created from $worktree, which has its own core.hooksPath"
      fi
    done <<WORKTREES
$(linked_worktrees)
WORKTREES
  fi
}

hook_needs_confirmation() { [ "$hook_state" = foreign ] || { [ "$hook_state" = absent ] && [ -n "$external" ]; }; }

# ---- Changes ----

own_script() { regular_hook "$script" && sed -n 2p "$script" | grep -q "^# $name: "; }

# Copies the script into the Git directory, where the hook finds it without the skill.
install_script() {
  if [ -e "$script" ] || [ -L "$script" ]; then
    if [ "$0" -ef "$script" ]; then return 0; fi
    own_script || die "$script exists and does not belong to this skill"
  fi
  cp "$0" "$script.$$" && mv -f "$script.$$" "$script" || { rm -f "$script.$$"; die "cannot write $script"; }
}

install_hook() {
  temporary=$hook.$name.$$
  if [ "$hook_state" = absent ]; then
    mkdir -p "$hooks" && { say "$created_hook"; hook_block; } >"$temporary" && chmod +x "$temporary"
  else
    # The block goes first, because an existing hook may exit or exec. cp -p keeps its mode. The shebang gets its line break even
    # when the file has none, so the block never joins it.
    cp -p "$hook" "$temporary" && { printf '%s\n' "$(head -n 1 "$hook")"; hook_block; tail -n +2 "$hook"; } >"$temporary"
  fi && mv -f "$temporary" "$hook" || { rm -f "$temporary"; die "cannot write $hook"; }
  hook_state=installed
}

# Takes Git's own lock on the repository configuration, which also keeps overlapping runs from changing the hook at the same time.
lock_configuration() {
  configuration=$common/config
  [ ! -L "$configuration" ] || die "the repository configuration is a link: $configuration"
  (set -C && : >"$configuration.lock") 2>/dev/null || die "the repository configuration is locked or not writable: $configuration"
  lock=$configuration.lock
}

# Adds the lines of $1 that the configuration does not hold yet in one step and releases the lock. One git config call per file
# takes minutes for a large selection.
# The paths need no escaping: names with a quote, backslash or control character are never selected. printf writes the tab,
# because BSD sed, as on macOS, reads \t in a replacement as a plain t.
configure() {
  added=$(new_lines "$(configured_files)" "$1")
  if [ -z "$added" ]; then rm -f "$lock"; lock=; return 0; fi
  cp -p "$configuration" "$lock" &&
    { printf '\n[%s]\n' "${key%%.*}" && printf '%s\n' "$added" | while IFS= read -r path; do printf '\t%s = "%s"\n' "${key#*.}" "$path"; done; } >>"$lock" &&
    mv -f "$lock" "$configuration" || die "cannot write $configuration"
  lock=
}

report() { printf '%-12s %s in %s%s\n' "$1" "$3" "$2" "${4:+ - $4}"; }

problem() { report "$@"; incomplete=1; }

# Checks configured file $2 in worktree $1 and adds it to $candidates when only the link is missing.
inspect_file() {
  destination=$1/$2
  if ! valid_path "$2"; then
    problem invalid "$1" "$2" "the configured path is not a plain path below the repository root"
  elif ! plain_file "$primary" "$2"; then
    problem unavailable "$1" "$2" "the primary checkout has no such regular file"
  elif ! plain_parents "$1" "$2"; then
    problem conflict "$1" "$2" "a parent directory is a link, a file, a submodule or not in its expected place"
  elif same_file "$primary/$2" "$destination"; then
    linked=$((linked + 1))
    present=$present$2$newline
  elif [ -e "$destination" ] || [ -L "$destination" ]; then
    # A regular file that this branch tracks is not provisioned, so it is skipped rather than reported as a conflict. A directory
    # with tracked files below it still blocks the path, which is why the destination must be a file itself.
    if [ -f "$destination" ] && [ ! -L "$destination" ] && git -C "$1" ls-files --error-unmatch -- ":(literal)$2" >/dev/null 2>&1; then
      [ "$mode" = hook ] || report skipped "$1" "$2" "tracked on the branch of this worktree"
    else
      problem conflict "$1" "$2" "a different file exists and was kept"
    fi
  else
    candidates=$candidates$2$newline
  fi
}

# Reduces $candidates to the files that checkout $1 ignores. Git reports a tracked path as not ignored, so this covers both rules.
keep_ignored() {
  ignored=$(printf '%s' "$candidates" | git -C "$1" -c core.quotePath=false check-ignore --stdin 2>/dev/null)
  if [ $? -gt 1 ]; then
    problem failed "$worktree" "all missing files" "Git could not check the ignore rules of $1"
    candidates=
    return
  fi
  remaining=$candidates
  candidates=
  # Git answers in the order of the questions.
  while IFS= read -r file && [ -n "$file" ]; do
    case $ignored$newline in
      "$file$newline"*)
        candidates=$candidates$file$newline
        ignored=${ignored#"$file"}
        ignored=${ignored#"$newline"}
        ;;
      *)
        if [ "$1" = "$primary" ]; then
          problem ineligible "$worktree" "$file" "tracked or no longer ignored in the primary checkout"
        elif [ "$mode" != hook ]; then
          report skipped "$worktree" "$file" "tracked or not ignored on the branch of this worktree"
        fi
        ;;
    esac
  done <<REMAINING
$remaining
REMAINING
}

# Reports the $present files that checkout $1 tracks or no longer ignores, because the next commit there can include them.
report_exposed() {
  ignored=$(printf '%s' "$present" | git -C "$1" -c core.quotePath=false check-ignore --stdin 2>/dev/null)
  if [ $? -gt 1 ]; then problem failed "$1" "all linked files" "Git could not check the ignore rules"; return; fi
  while IFS= read -r file; do
    if [ -n "$file" ]; then problem exposed "$1" "$file" "linked, but tracked or no longer ignored, so a commit can include it"; fi
  done <<EXPOSED
$(new_lines "$ignored" "$present")
EXPOSED
}

# Links the source files $2... into directory $1 with one ln, which never replaces a file, and verifies each result.
link_files() {
  target=$1
  shift
  failure=$({ [ -d "$target" ] || mkdir -p "$target"; } 2>&1 && ln "$@" "$target/" 2>&1)
  result=$?
  for source; do
    destination=$target/${source##*/}
    if same_file "$source" "$destination"; then
      created=$((created + 1))
    elif [ "$result" -eq 0 ]; then
      # ln succeeded without replacing anything, so this path is the one it just made.
      rm -f "$destination"
      problem failed "$worktree" "${source#"$primary"/}" "this filesystem did not create a hard link"
    else
      problem failed "$worktree" "${source#"$primary"/}" "no hard link was created"
    fi
  done
  if [ -n "$failure" ]; then say "$failure"; say "Hard links need permission and one filesystem that supports them."; fi
}

# Provisions $files in $worktree, or only inspects them when $mode is status.
provision_worktree() {
  linked=0
  created=0
  present=
  candidates=
  while IFS= read -r file; do
    if [ -n "$file" ]; then inspect_file "$worktree" "$file"; fi
  done <<FILES
$files
FILES
  if [ -n "$candidates" ]; then keep_ignored "$primary"; fi
  if [ -n "$candidates" ]; then keep_ignored "$worktree"; fi
  target=
  set --
  while IFS= read -r file && [ -n "$file" ]; do
    if [ "$mode" = status ]; then
      report missing "$worktree" "$file"
      continue
    fi
    parent=$worktree/$file
    parent=${parent%/*}
    # Files of one directory share one ln; the limit keeps its command line short.
    if [ $# -gt 0 ] && { [ "$parent" != "$target" ] || [ $# -ge 100 ]; }; then
      link_files "$target" "$@"
      set --
    fi
    target=$parent
    set -- "$@" "$primary/$file"
  done <<CANDIDATES
$candidates
CANDIDATES
  if [ $# -gt 0 ]; then link_files "$target" "$@"; fi
  if [ "$created" -gt 0 ]; then report created "$worktree" "$created file(s)"; fi
  if [ "$linked" -gt 0 ] && [ "$mode" != hook ]; then
    report linked "$worktree" "$linked file(s)"
    report_exposed "$primary"
    report_exposed "$worktree"
  fi
}

provision_all() {
  files=$(configured_files)
  while IFS= read -r worktree; do
    [ -n "$worktree" ] || continue
    if is_checkout "$worktree"; then
      provision_worktree
    else
      say "unavailable  worktree $worktree"
      [ -z "$files" ] || incomplete=1
    fi
  done <<WORKTREES
$(linked_worktrees)
WORKTREES
}

# ---- Commands ----

command_status() {
  [ $# -eq 0 ] || usage
  mode=status
  say "primary      $primary"
  files=$(configured_files)
  if [ -z "$files" ]; then say "files        none configured"; else printf '%s\n' "$files" | sed 's/^/file         /'; fi
  inspect_hook
  describe_hook
  if { [ "$hook_state" = installed ] || [ "$hook_state" = maintained ]; } && [ ! -f "$script" ]; then say "             inactive: $script is missing"; fi
  provision_all
}

command_preview() {
  resolve "$@"
  say "primary      $primary"
  new_lines '' "$selected" | sed 's/^/eligible     /'
  linked_worktrees | sed 's/^/worktree     /'
  inspect_hook
  describe_hook
  if hook_needs_confirmation; then say "             adding to it needs confirmation"; fi
  say "Nothing was changed."
}

command_add() {
  resolve "$@"
  lock_configuration
  inspect_hook
  if hook_needs_confirmation && [ -z "$confirm" ]; then
    describe_hook
    say "The managed block would be added there and everything else kept. Nothing was changed. Confirm with --confirm."
    exit 3
  fi
  install_script
  case $hook_state in absent | foreign) install_hook ;; esac
  configure "$selected"
  if [ -n "$added" ]; then printf '%s\n' "$added" | sed 's/^/configured   /'; fi
  describe_hook
  if [ "$hook_state" = blocked ]; then
    incomplete=1
    say "New worktrees are not provisioned automatically. To enable it, add this block directly below the #! line of the post-checkout hook you maintain:"
    hook_block
  fi
  provision_all
}

command_hook() {
  files=$(configured_files)
  [ -n "$files" ] || exit 0
  worktree=$(git rev-parse --path-format=absolute --show-toplevel) || exit 0
  if [ "$worktree" -ef "$primary" ]; then exit 0; fi
  provision_worktree
  # A provisioning problem must not turn a successful checkout into a failure.
  exit 0
}

# Lists the active hooks in directory $1 apart from a post-checkout hook that is entirely ours.
other_hooks() {
  for candidate in "$1"/*; do
    case $candidate in *.sample) continue ;; esac
    if [ ! -f "$candidate" ] || [ ! -x "$candidate" ]; then continue; fi
    if [ "$candidate" = "$1/post-checkout" ] && holds_block "$candidate" && only_block "$candidate"; then continue; fi
    say "active hook  $candidate"
  done
}

command_uninstall() {
  confirm=
  case $# in 0) ;; 1) [ "$1" = --confirm ] || usage; confirm=1 ;; *) usage ;; esac
  # Before anything is removed, so a locked configuration cannot stop the removal halfway.
  lock_configuration
  inspect_hook
  files=$(configured_files)
  owned=
  others=
  shared=
  # The default directory may still hold the block when core.hooksPath was set after the installation.
  directories=$common/hooks
  case $hooks in
    /* | [A-Za-z]:[/\\]*) [ "$hooks" -ef "$directories" ] || directories=$hooks$newline$directories ;;
  esac
  while IFS= read -r directory; do
    if [ ! -d "$directory" ] || in_work_tree "$directory"; then continue; fi
    holds_block "$directory/post-checkout"
    case $? in
      0)
        if shared_directory "$directory"; then
          # Without a script or files, this repository never used the block there, so it belongs to another one.
          if [ -z "$files" ] && ! own_script; then
            say "kept         the block in $directory/post-checkout, which another repository installed"
            continue
          fi
          shared=${shared:+$shared$newline}$directory/post-checkout
        fi
        owned=${owned:+$owned$newline}$directory/post-checkout
        ;;
      2) die "the managed block in $directory/post-checkout was changed, so its ownership is unclear; nothing was changed" ;;
    esac
  done <<DIRECTORIES
$directories
DIRECTORIES
  # Only the effective directory holds active hooks.
  if [ -d "$effective" ]; then others=$(other_hooks "$effective"); fi
  hooks_in_configuration=$(git -C "$primary" config --name-only --get-regexp '^hook\..*\.command$')
  if [ -n "$hooks_in_configuration" ]; then others=${others:+$others$newline}$hooks_in_configuration; fi
  if [ -z "$owned" ] && [ -z "$files" ] && [ ! -e "$script" ]; then say "Nothing is installed."; return; fi
  if [ -z "$confirm" ] && [ -n "$others$shared" ]; then
    if [ -n "$others" ]; then say "$others"; fi
    if [ -n "$shared" ]; then
      printf '%s\n' "$shared" | sed 's/^/shared hook  /'
      say "             It is outside this repository; other repositories that use this skill lose automatic provisioning"
    fi
    say "Only the $name block, script and configuration would be removed. Nothing was changed. Confirm with --confirm."
    exit 3
  fi
  if [ "$hook_state" = maintained ]; then say "kept         the block in $hook, which is yours to remove; it does nothing without the script"; fi
  if [ -n "$files" ]; then
    # Prepared in the lock file and put in place after the hooks, so a failure before that leaves the configuration as it was.
    cp -p "$configuration" "$lock" && git config --file "$lock" --unset-all "$key" || die "cannot write $configuration"
  fi
  while IFS= read -r hook; do
    [ -n "$hook" ] || continue
    if only_block "$hook"; then
      rm -f "$hook" || die "cannot remove $hook"
    else
      temporary=$hook.$name.$$
      cp -p "$hook" "$temporary" && without_block "$hook" >"$temporary" && mv -f "$temporary" "$hook" || { rm -f "$temporary"; die "cannot write $hook"; }
    fi
    say "removed      the post-checkout integration in $hook"
  done <<OWNED
$owned
OWNED
  if [ -n "$files" ]; then
    mv -f "$lock" "$configuration" || die "cannot write $configuration"
    lock=
    say "removed      the $key configuration"
  fi
  if own_script; then
    rm -f "$script" || die "cannot remove $script"
    say "removed      $script"
  fi
  say "Existing hard links were kept."
}

[ $# -gt 0 ] || usage
command=$1
shift
case $command in status | preview | add | uninstall | hook) ;; *) usage ;; esac

# Git exports variables that pin its hooks to one checkout; every call here names its own. Configuration from "git -c" or the
# environment stays, because it can hold effective ignore rules.
repository_variables=$(git rev-parse --local-env-vars) || die "Git is required"
repository_variables=$(printf '%s\n' "$repository_variables" | grep -v '^GIT_CONFIG_')
# shellcheck disable=SC2086
unset $repository_variables
common=$(git rev-parse --path-format=absolute --git-common-dir 2>/dev/null) && [ -d "$common" ] || die "run this inside a Git repository, with Git 2.31 or later"
script=$common/$name.sh
mode=$command
incomplete=0
# An interrupted run must not leave Git's configuration locked.
lock=
temporary=
trap 'rm -f ${lock:+"$lock"} ${temporary:+"$temporary"}' EXIT
trap 'exit 1' HUP INT TERM
find_primary
"command_$command" "$@"
exit "$incomplete"

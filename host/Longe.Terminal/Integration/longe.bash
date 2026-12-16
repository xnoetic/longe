# Prompt markers and Ctrl+G for bash. Ported from longe-legacy 7d9f6a6 ShellIntegration/bash-pre.sh
# and bash-post.sh. Loaded after the user's own ~/.bashrc, which is never edited.
case $- in
    *i*) ;;
    *) return 0 ;;
esac
[ -t 1 ] || return 0
[ -n "${LONGE_TERMINAL_DIR:-}" ] || return 0
export -n LONGE_TERMINAL_DIR LONGE_TERMINAL_MARK
[ -z "${__longe_cmd_running:-}" ] || return 0

# OSC 133 prompt boundaries (A = prompt start, B = prompt end / input start,
# C = command start, D;<exit> = command end). bash has no preexec hook, so this
# follows the bash-preexec design:
#   - PROMPT_COMMAND gets __longe_precmd prepended (it must see the previous
#     command's $? to emit D, and it disarms preexec) and the DEBUG-trap
#     installer plus __longe_preexec_arm appended (arm runs once every
#     prompt-command entry has run). Existing entries are kept, in both the
#     string form and the bash 5.1+ array form; nothing is overwritten.
#   - The DEBUG trap fires before every simple command. It emits B/C only while
#     armed and disarms on the first hit, so one command line (`a && b`,
#     `a | b`, `a; b`) yields exactly one B/C pair, emitted before its D.
#   - It never emits for prompt-command entries: precmd disarms before the
#     user's own entries run, and entries added to PROMPT_COMMAND later (which
#     may land outside our precmd/arm pair) are matched by text and disarm too.
#   - It ignores programmable-completion functions (COMP_LINE set), subshells
#     (BASH_SUBSHELL > 0, only reachable with `set -T`) and our own helpers.
#   - The DEBUG trap is installed at the first prompt, not while this file is
#     sourced: without `set -T` bash hides the current DEBUG trap from sourced
#     files and functions, so `trap -p DEBUG` is only reliable from top-level
#     PROMPT_COMMAND code. Whatever DEBUG trap exists at that point (set before
#     or after this file in ~/.bashrc) is chained: it still runs on every DEBUG
#     event, before our logic, and its exit status is what the trap returns
#     (so `shopt -s extdebug` skip semantics of that trap are preserved; our
#     own logic never asks to skip).
#
# Known limitations (same family as bash-preexec):
#   - A DEBUG trap installed after the first prompt replaces ours; markers stop.
#   - The chained trap runs inside a shell function, so a `return` or `local`
#     in it behaves as in a function body.
#   - A command line with no simple command in this shell (e.g. only a
#     `( ... )` subshell) fires no DEBUG trap, so it gets no B/C/D.
#   - A command line whose text equals a PROMPT_COMMAND entry is treated as
#     that entry: no B/C/D is emitted for it.
#   - Commands run by `bind -x` key bindings that are not our own helpers are
#     seen like a typed command and may emit an extra B/C.
#   - B is emitted together with C (we do not rewrite PS1), so B marks the end
#     of input rather than the end of the prompt.
__longe_cmd_running=0
__longe_preexec_armed=
__longe_prev_debug_trap=${__longe_prev_debug_trap-}

# __longe_osc_text <var> <text>: percent-encode into <var>. Text that is too long or holds other
# control characters is left out: a line that was cut or altered must never be offered for running again.
__longe_osc_text() {
    local s=$2
    if [ "${#s}" -gt 4096 ]; then
        s=
    else
        s=${s//\%/%25}
        s=${s//$'\n'/%0A}
        s=${s//$'\t'/%09}
        case "$s" in *[[:cntrl:]]*) s= ;; esac
    fi
    builtin printf -v "$1" '%s' "$s"
}

# __longe_last_entry <number-var> <text-var>: the newest history entry. $BASH_COMMAND holds only the
# first simple command of `a && b`, so the typed line has to come from the history. One subshell.
# Parameter expansion only: `=~` would overwrite the BASH_REMATCH the user's next command may read.
__longe_last_entry() {
    local entry digits
    entry=$(HISTTIMEFORMAT= builtin history 1 2>/dev/null)
    entry=${entry#"${entry%%[![:space:]]*}"}
    digits=${entry%%[!0-9]*}
    entry=${entry#"$digits"}
    builtin printf -v "$1" '%s' "$digits"
    builtin printf -v "$2" '%s' "${entry:2}"
}

# First PROMPT_COMMAND entry: D for the finished command line, then OSC 7 cwd + A.
__longe_precmd() {
    local last_exit=$?
    __longe_preexec_armed=
    if [ "$__longe_cmd_running" = 1 ]; then
        builtin printf '\e]133;D;%s\a' "$last_exit"
        __longe_cmd_running=0
    fi
    local __longe_cwd __longe_skip
    # What the history held before the first command. Later numbers are read as commands start.
    [ -n "${__longe_history_seen+set}" ] || __longe_last_entry __longe_history_seen __longe_skip
    __longe_osc_text __longe_cwd "$PWD"
    [ -z "$__longe_cwd" ] || builtin printf '\e]7;file://%s\a' "${__longe_cwd// /%20}"
    builtin printf '\e]133;A\a'
    # Hand the original status on to the user's own prompt-command entries.
    return "$last_exit"
}

# Last PROMPT_COMMAND entry: the next DEBUG event is the user's command line.
__longe_preexec_arm() {
    __longe_preexec_armed=1
}

# __longe_trim <var> <text>: strip surrounding whitespace into <var> (no fork).
__longe_trim() {
    local s=$2
    s=${s#"${s%%[![:space:]]*}"}
    s=${s%"${s##*[![:space:]]}"}
    builtin printf -v "$1" '%s' "$s"
}

# Is $1 one of the PROMPT_COMMAND entries (split on newlines and `;`)?
__longe_in_prompt_command() {
    local IFS=$'\n;' entry trimmed wanted
    local -a entries
    __longe_trim wanted "$1"
    builtin read -rd '' -a entries <<< "${PROMPT_COMMAND[*]:-}"
    for entry in "${entries[@]}"; do
        __longe_trim trimmed "$entry"
        [ "$trimmed" = "$wanted" ] && return 0
    done
    return 1
}

# DEBUG trap body. $1 is the caller's $_, re-emitted by the trap string itself
# so `cmd foo && echo $_` still sees `foo`.
__longe_debug_trap() {
    local prev_status=0
    if [ -n "$__longe_prev_debug_trap" ]; then
        builtin eval "$__longe_prev_debug_trap"
        prev_status=$?
    fi
    if [ -n "${COMP_LINE:-}" ] || [ "${BASH_SUBSHELL:-0}" != 0 ]; then
        return "$prev_status"
    fi
    case "$BASH_COMMAND" in
        __longe_*) return "$prev_status" ;;
    esac
    [ -n "$__longe_preexec_armed" ] || return "$prev_status"
    __longe_preexec_armed=
    if __longe_in_prompt_command "$BASH_COMMAND"; then
        return "$prev_status"
    fi
    # An unchanged number means bash did not record this line (HISTCONTROL, history off), so what
    # the history holds is some earlier command. Report nothing rather than that one.
    local __longe_number __longe_line
    __longe_last_entry __longe_number __longe_line
    builtin printf '\e]133;B\a'
    if [ "$__longe_number" != "$__longe_history_seen" ]; then
        __longe_history_seen=$__longe_number
        __longe_osc_text __longe_line "$__longe_line"
        [ -z "$__longe_line" ] || builtin printf '\e]133;L;%s;%s\a' "$LONGE_TERMINAL_MARK" "$__longe_line"
    fi
    builtin printf '\e]133;C\a'
    __longe_cmd_running=1
    return "$prev_status"
}

# Called once from top-level PROMPT_COMMAND code with `trap -p DEBUG` output.
# `declare -ft` gives this single function the `functrace` attribute so that
# on bash 3.2 (macOS `/bin/bash`) setting `trap ... DEBUG` inside the function
# updates the shell's global DEBUG trap instead of reverting on function return.
__longe_install_debug_trap() {
    __longe_debug_trap_installed=1
    case "$1" in
        *__longe_debug_trap*) ;;
        '') __longe_prev_debug_trap= ;;
        *)
            # `trap -p` prints `trap -- '<action>' DEBUG`, quoted for reuse as
            # shell input; eval recovers the action verbatim.
            builtin eval "set -- $1"
            __longe_prev_debug_trap=$3
            ;;
    esac
    trap '__longe_debug_trap "$_"' DEBUG
}
declare -ft __longe_install_debug_trap

# The installer entry is a plain top-level test so that, once installed, it
# costs no fork; it sits after the user's entries so their $? is untouched.
__longe_install_entry='[ -n "${__longe_debug_trap_installed:-}" ] || __longe_install_debug_trap "$(trap -p DEBUG)"'
case "$(declare -p PROMPT_COMMAND 2>/dev/null)" in
    *__longe_precmd*) ;;
    'declare -a'*)
        PROMPT_COMMAND=(__longe_precmd "${PROMPT_COMMAND[@]}" "$__longe_install_entry" __longe_preexec_arm)
        ;;
    *)
        if [ -n "${PROMPT_COMMAND:-}" ]; then
            PROMPT_COMMAND="__longe_precmd"$'\n'"$PROMPT_COMMAND"$'\n'"$__longe_install_entry"$'\n'"__longe_preexec_arm"
        else
            PROMPT_COMMAND="__longe_precmd"$'\n'"$__longe_install_entry"$'\n'"__longe_preexec_arm"
        fi
        ;;
esac
unset __longe_install_entry

# S-48. bash has no ghost text. Ctrl+G inserts one model suggestion at the cursor. The Host answers
# only after the user turned the model on. bash before 4.0 (macOS /bin/bash) cannot edit the line here.
if [ "${BASH_VERSINFO[0]}" -ge 4 ]; then
    __longe_accept_model() {
        [ -n "$READLINE_LINE" ] || return 0
        local out
        out=$(builtin printf '%s' "$READLINE_LINE" | "$LONGE_TERMINAL_DIR/../scripts/suggest" "$LONGE_TERMINAL_DIR" 2>/dev/null) || out=""
        if [ -n "$out" ]; then
            READLINE_LINE="${READLINE_LINE:0:$READLINE_POINT}${out}${READLINE_LINE:$READLINE_POINT}"
            READLINE_POINT=$(( READLINE_POINT + ${#out} ))
        fi
    }
    bind -x '"\C-g": __longe_accept_model' 2>/dev/null || true
fi

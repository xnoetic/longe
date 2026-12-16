# Prompt markers and Ctrl+G for fish. Ported from longe-legacy 7d9f6a6 ShellIntegration/fish-pre.fish
# and fish-post.fish. fish keeps its own suggestions; the model is only asked on Ctrl+G.
status --is-interactive; or return 0
# Same gate as bash/zsh: OSC 133 bytes only go to a terminal, never to a pipe.
test -t 1; or return 0
set -q LONGE_TERMINAL_DIR; or return 0
set -gu LONGE_TERMINAL_DIR $LONGE_TERMINAL_DIR

function __longe_fish_prompt_start --on-event fish_prompt
    set -l cwd (string replace -a '%' '%25' -- "$PWD" | string replace -a ' ' '%20')
    printf '\e]7;file://%s\a\e]133;A\a' "$cwd"
end

function __longe_fish_command_start --on-event fish_preexec
    set -l cmd (string sub -l 240 -- (string replace -ra '[\r\n\e\a]+' ' ' -- "$argv[1]"))
    printf '\e]133;B\a\e]133;L;%s\a\e]133;C\a' "$cmd"
end

function __longe_fish_command_end --on-event fish_postexec
    printf '\e]133;D;%s\a' $status
end

function __longe_fish_model --description 'Append one model suggestion'
    set -l buffer (commandline)
    test -z "$buffer"; and return
    set -l out (printf '%s' "$buffer" | "$LONGE_TERMINAL_DIR/../scripts/suggest" "$LONGE_TERMINAL_DIR" 2>/dev/null)
    test -n "$out"; and commandline -a -- "$out"
end
bind \cg __longe_fish_model 2>/dev/null; or true

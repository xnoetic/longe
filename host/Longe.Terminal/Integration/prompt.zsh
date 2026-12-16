[[ -o interactive && -t 1 && -n ${LONGE_TERMINAL_DIR-} ]] || return 0
# Programs run from this shell do not need to know where its private files are, or the mark that
# tells its own reports from look-alikes in program output.
typeset -g +x LONGE_TERMINAL_DIR LONGE_TERMINAL_MARK
# Another copy of this engine, or one the user installed from the earlier Longe, keeps working alone.
(( $+functions[_longe_autosuggest_bind_widget] )) && return 0

# OSC 133 prompt boundaries (A prompt, B input end, L;<mark>;<line> the typed line, C command start,
# D;<exit> command end) and OSC 7 working directory. D-42, R-23.
# Ported from longe-legacy 7d9f6a6 ShellIntegration/zsh-pre.sh and extended for command blocks.
typeset -g _LONGE_PREEXEC_RUN=0
# Percent-encode into REPLY. Text that is too long or holds other control characters is left out:
# a line that was cut or altered must never be offered for running again.
_longe_osc_text() {
    emulate -L zsh
    local s="$1"
    REPLY=""
    (( ${#s} <= 4096 )) || return 0
    s="${s//\%/%25}"
    s="${s//$'\n'/%0A}"
    s="${s//$'\t'/%09}"
    [[ $s == *[[:cntrl:]]* ]] || REPLY="$s"
}
_longe_precmd() {
    local last=$?
    if (( _LONGE_PREEXEC_RUN )); then
        builtin printf '\e]133;D;%s\a' "$last"
        _LONGE_PREEXEC_RUN=0
    fi
    local REPLY=""
    _longe_osc_text "$PWD"
    [[ -n $REPLY ]] && builtin printf '\e]7;file://%s\a' "${REPLY// /%20}"
    builtin printf '\e]133;A\a'
    _longe_sources
}
_longe_preexec() {
    _LONGE_PREEXEC_RUN=1
    local REPLY=""
    _longe_osc_text "$1"
    builtin printf '\e]133;B\a'
    [[ -n $REPLY ]] && builtin printf '\e]133;L;%s;%s\a' "$LONGE_TERMINAL_MARK" "$REPLY"
    builtin printf '\e]133;C\a'
}
# R-23. The user's choices in 「自动补全」, one source per line. No fork and no network.
_longe_sources() {
    [[ -r $LONGE_TERMINAL_DIR/sources ]] || return 0
    local -a chosen
    chosen=(${(f)"$(<$LONGE_TERMINAL_DIR/sources)"})
    LONGE_AUTOSUGGEST_STRATEGY=(${chosen:#off})
}
autoload -Uz add-zsh-hook
add-zsh-hook precmd _longe_precmd
add-zsh-hook preexec _longe_preexec

# S-48. Ask the Host over this terminal's private socket. The Host refuses unless the user turned
# the model on. The current line is the only thing sent.
_longe_model_suggestion() {
    emulate -L zsh
    local line="$1"
    reply=""
    [[ -n $line && -S $LONGE_TERMINAL_DIR/s ]] || return 0
    zmodload zsh/net/socket zsh/zselect 2>/dev/null || return 0
    # Wait for a pause. The next key ends this subshell, so a fast typist sends nothing.
    zselect -t 8 2>/dev/null
    local REPLY
    zsocket $LONGE_TERMINAL_DIR/s 2>/dev/null || return 0
    local -i fd=$REPLY
    builtin print -rnu $fd -- "$line"$'\0' 2>/dev/null
    IFS= builtin read -r -t 5 -d $'\0' -u $fd reply 2>/dev/null || reply=""
    exec {fd}>&-
}

# The user already has zsh-autosuggestions. Two engines would draw over each other, so only lend
# it the model source. Its own strategies, keys and colours stay as they are.
if (( $+functions[_zsh_autosuggest_start] )); then
    _zsh_autosuggest_strategy_longe() {
        local reply
        _longe_model_suggestion "$1"
        typeset -g suggestion=""
        [[ -n $reply ]] && suggestion="$1$reply"
    }
    _longe_sources() {
        local now=off
        [[ -r $LONGE_TERMINAL_DIR/sources && " ${(f)"$(<$LONGE_TERMINAL_DIR/sources)"} " == *" model "* ]] && now=on
        ZSH_AUTOSUGGEST_STRATEGY=(${ZSH_AUTOSUGGEST_STRATEGY:#longe})
        [[ $now == on ]] && ZSH_AUTOSUGGEST_STRATEGY+=(longe)
        return 0
    }
    return 0
fi

# Command and path suggestions need zsh's completion system. Many users already start it.
if (( ! $+functions[compdef] )); then
    autoload -Uz compinit && compinit -i -d $LONGE_TERMINAL_DIR/../zcompdump
fi

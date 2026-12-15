# S-47. Restore the user's directory before their .zshrc, so nested shells never come back here.
if (( _longe_had_zdotdir )); then
    export ZDOTDIR=$_longe_zdotdir
else
    unset ZDOTDIR
fi
# /etc/zshrc on macOS derives the history file from ZDOTDIR and has already run.
[[ ${HISTFILE-} == $_longe_scripts/* ]] && HISTFILE=${ZDOTDIR:-$HOME}/${HISTFILE:t}
[[ -r ${ZDOTDIR:-$HOME}/.zshrc ]] && builtin source ${ZDOTDIR:-$HOME}/.zshrc
builtin source $_longe_scripts/longe.zsh
unset _longe_scripts _longe_had_zdotdir _longe_zdotdir

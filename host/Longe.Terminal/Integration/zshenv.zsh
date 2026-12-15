# S-47. Longe starts zsh with its own ZDOTDIR so that suggestions load after the user's files.
# Every file of the user's is still read from its own place, and nothing there is edited.
typeset -g _longe_scripts=$ZDOTDIR
typeset -gi _longe_had_zdotdir=$+LONGE_USER_ZDOTDIR
if (( _longe_had_zdotdir )); then
    export ZDOTDIR=$LONGE_USER_ZDOTDIR
else
    unset ZDOTDIR
fi
unset LONGE_USER_ZDOTDIR
[[ -r ${ZDOTDIR:-$HOME}/.zshenv ]] && builtin source ${ZDOTDIR:-$HOME}/.zshenv
# The user's .zshenv may choose another directory. Remember its answer for the next file.
typeset -gi _longe_had_zdotdir=$+ZDOTDIR
typeset -g _longe_zdotdir=${ZDOTDIR-}
ZDOTDIR=$_longe_scripts

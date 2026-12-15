# -----------------------------------------------------------------------------
# S-47. Ghost text for the interactive zsh.
#
# Ported from longe-legacy 7d9f6a6 ShellIntegration/longe-autosuggest.zsh, itself derived from
# zsh-autosuggestions v0.7.1 (MIT, licence text in LICENSE-zsh-autosuggestions).
# Changes from that copy:
#   - history answers at once; completion and the model run in a background subshell that the next
#     key ends, so typing never waits for them (the old chain was synchronous by default)
#   - the model source asks the Host over a private socket instead of starting a CLI per key
#   - accept by word also takes the words after a leading space, and has default keys
#   - no acceptance log
# Keys: Right/End accept the whole suggestion, Alt+Right/Ctrl+Right/Alt+F its next word. Without a
# suggestion, or in mid-line, each key keeps its normal meaning. Esc is never bound: every arrow
# and Alt key begins with it.
# -----------------------------------------------------------------------------
zmodload zsh/zpty 2>/dev/null
autoload -Uz add-zsh-hook 2>/dev/null

# --- configuration -----------------------------------------------------------
typeset -g LONGE_AUTOSUGGEST_HIGHLIGHT_STYLE="${LONGE_AUTOSUGGEST_HIGHLIGHT_STYLE:-fg=8}"
typeset -g LONGE_AUTOSUGGEST_BUFFER_MAX_SIZE="${LONGE_AUTOSUGGEST_BUFFER_MAX_SIZE:-1048576}"
typeset -g LONGE_AUTOSUGGEST_HISTORY_IGNORE="${LONGE_AUTOSUGGEST_HISTORY_IGNORE:-}"
typeset -g LONGE_AUTOSUGGEST_COMPLETION_IGNORE="${LONGE_AUTOSUGGEST_COMPLETION_IGNORE:-}"
typeset -ga LONGE_AUTOSUGGEST_STRATEGY
# The Host writes the user's choice; _longe_sources reads it before every prompt.
if (( ${#LONGE_AUTOSUGGEST_STRATEGY[@]} == 0 )); then
    LONGE_AUTOSUGGEST_STRATEGY=(history match_prev_cmd completion)
fi
typeset -g LONGE_AUTOSUGGEST_COMPLETIONS_PTY_NAME="${LONGE_AUTOSUGGEST_COMPLETIONS_PTY_NAME:-longe_autosuggest_completions_pty}"
typeset -g LONGE_AUTOSUGGEST_ACCEPT_WIDGETS=()
typeset -g LONGE_AUTOSUGGEST_PARTIAL_ACCEPT_WIDGETS=()
typeset -g LONGE_AUTOSUGGEST_EXECUTE_WIDGETS=()
typeset -g LONGE_AUTOSUGGEST_CLEAR_WIDGETS=()
typeset -g LONGE_AUTOSUGGEST_IGNORE_WIDGETS=()

# --- state -------------------------------------------------------------------
typeset -g _LONGE_AUTOSUGGEST_LAST_POSTDISPLAY
typeset -g _LONGE_AUTOSUGGEST_LAST_HIGHLIGHT
typeset -g _LONGE_AUTOSUGGEST_FOR
typeset -g _LONGE_AUTOSUGGEST_ASYNC_FD
typeset -g _LONGE_AUTOSUGGEST_ASYNC_PID
# Which source produced the visible suggestion. Empty when there is none.
typeset -g _LONGE_AUTOSUGGEST_SOURCE=""

# -----------------------------------------------------------------------------
# highlight lifecycle — exactly one POSTDISPLAY span at a time
# -----------------------------------------------------------------------------
_longe_autosuggest_highlight_apply() {
    _LONGE_AUTOSUGGEST_FOR="$BUFFER"
    # 旧版写成 "P0 长度"，从整行开头算起，变灰的是已输入的字。灰字从 BUFFER 末尾开始。
    _LONGE_AUTOSUGGEST_LAST_HIGHLIGHT="$#BUFFER $(( $#BUFFER + $#POSTDISPLAY )) $LONGE_AUTOSUGGEST_HIGHLIGHT_STYLE"
    region_highlight+=("$_LONGE_AUTOSUGGEST_LAST_HIGHLIGHT")
}

_longe_autosuggest_highlight_reset() {
    if [[ -n "$_LONGE_AUTOSUGGEST_LAST_HIGHLIGHT" ]]; then
        # 在灰字前插入字符时 zsh 会移动区段的起点，按原字符串找不到它，接受后的字就一直是灰的。
        # 按样式清掉全部。别的插件每次重绘都会重建自己的区段。
        region_highlight=("${(@)region_highlight:#*" $LONGE_AUTOSUGGEST_HIGHLIGHT_STYLE"}")
        unset _LONGE_AUTOSUGGEST_LAST_HIGHLIGHT
    fi
}

_longe_autosuggest_clear() {
    _longe_autosuggest_highlight_reset
    _LONGE_AUTOSUGGEST_SOURCE=""
    if [[ -n "$POSTDISPLAY" ]]; then
        POSTDISPLAY=""
        _LONGE_AUTOSUGGEST_LAST_POSTDISPLAY=""
    fi
}

# -----------------------------------------------------------------------------
# strategy: history — most recent history line that extends the buffer
# -----------------------------------------------------------------------------
_longe_autosuggest_strategy_history() {
    emulate -L zsh
    setopt EXTENDED_GLOB
    [[ -n "$LONGE_AUTOSUGGEST_HISTORY_IGNORE" && "$BUFFER" == $~LONGE_AUTOSUGGEST_HISTORY_IGNORE ]] && return 0
    # (b) escapes pattern metacharacters so BUFFER is matched literally.
    local prefix="${(b)BUFFER}"
    suggestion="${history[(r)${prefix}*]}"
    # 只有「严格更长」的历史行才能做 ghost（等于 buffer 重述没有意义）。
    [[ -n "$suggestion" && "$suggestion" != "$BUFFER" ]] || { suggestion=""; return 0; }
    suggestion="${suggestion#"$BUFFER"}"
    [[ -n "$suggestion" ]] || suggestion=""
}

# -----------------------------------------------------------------------------
# strategy: match_prev_cmd — most recent history line after the same prev cmd
# -----------------------------------------------------------------------------
_longe_autosuggest_strategy_match_prev_cmd() {
    emulate -L zsh
    setopt EXTENDED_GLOB
    [[ -n "$LONGE_AUTOSUGGEST_HISTORY_IGNORE" && "$BUFFER" == $~LONGE_AUTOSUGGEST_HISTORY_IGNORE ]] && return 0
    local prefix="${(b)BUFFER}"
    local prev_cmd="${history[$((HISTCMD - 1))]-}"
    [[ -n "$prev_cmd" ]] || return 0
    local -a keys
    keys=(${(k)history[(R)${prefix}*]})
    local k cand
    for k in "${keys[@]}"; do
        (( k > 1 )) || continue
        [[ "${history[$((k - 1))]-}" == "$prev_cmd" ]] || continue
        cand="${history[$k]}"
        [[ -n "$cand" && "$cand" != "$BUFFER" ]] || { suggestion=""; return 0; }
        suggestion="${cand#"$BUFFER"}"
        [[ -n "$suggestion" ]] || suggestion=""
        return 0
    done
}

# -----------------------------------------------------------------------------
# strategy: completion — capture the user's native zsh completion over zpty
# -----------------------------------------------------------------------------
# 每次取建议都 fork 一个子 shell 跑用户自己的原生补全：
#   - 命令行作为数据交给子 shell，不往 pty 里「敲」。里面的 Tab、换行、^U 等只是内容。
#     唯一敲进去的是一个 Tab，用来触发捕获 widget。
#   - 后台子 shell 里 ZLE 不在工作（`zle` 返回 1），旧版在这里直接放弃，所以它的补全只能
#     同步跑、每键最多卡 200ms。这里照上游的异步做法，在 pty 里用 vared 打开同一行。
#   - 捕获 post-hook 只做两件事：compstate[insert]=1（插入首个候选）与 unset
#     'compstate[list]'（不列候选）。绝不 compadd。
#   - 补全期间的重绘只落在 pty 里。读侧以 NUL 定帧，超时放弃并回收子进程。
# 前置条件：已 compinit。
typeset -g LONGE_AUTOSUGGEST_COMPLETION_TIMEOUT_MS="${LONGE_AUTOSUGGEST_COMPLETION_TIMEOUT_MS:-500}"

_longe_autosuggest_capture_postcompletion() {
    # 总是把第一个候选插入 BUFFER；不列候选，也不把 compstate[list] 塞回候选表（上游同款）。
    compstate[insert]=1
    unset 'compstate[list]'
}

_longe_autosuggest_capture_completion_widget() {
    # comppostfuncs 在全部候选收集完后调用，可改 compstate 决定如何处理候选。
    local -a +h comppostfuncs
    comppostfuncs=(_longe_autosuggest_capture_postcompletion)
    # 只在行尾捕获补全。
    CURSOR=$#BUFFER
    # 直接调包着 .complete-word 的补全 widget（compinit 注册），不经我们自己的
    # 包装，避免递归取建议。
    local cw="${(k)widgets[(r)completion:.complete-word:_main_complete]}"
    [[ -n "$cw" ]] && zle -- "$cw"
    # 不做 cr/lf 变换；必须紧挨输出之前设置（pty 从端）。
    command stty -onlcr -ocrnl </dev/tty 2>/dev/null
    builtin print -rn -- $'\0'"$BUFFER"$'\0'
}

_longe_autosuggest_capture_setup() {
    # 只作用于 zpty fork 出的子进程，不改用户 shell 的 zstyle：
    # 尽量避免与前缀不符的建议。
    zstyle ':completion:*' matcher-list ''
    zstyle ':completion:*' path-completion false
    zstyle ':completion:*' max-errors 0 not-numeric
    # 灰字只要首个候选，不要描述：省掉 whatis 之类的外部调用。
    zstyle ':completion:*' verbose no
    zstyle ':completion:*' extra-verbose no
}

# 子进程里 autoload 的补全函数不会回传父进程。首次取补全前在父 shell 里预载最常用的一组
# （只加载定义，不执行），之后的子进程直接继承。不在父 shell 扫 PATH：慢 PATH 会卡住键入。
typeset -g _LONGE_AUTOSUGGEST_COMPLETION_PRELOADED=0
_longe_autosuggest_capture_preload() {
    (( _LONGE_AUTOSUGGEST_COMPLETION_PRELOADED )) && return 0
    _LONGE_AUTOSUGGEST_COMPLETION_PRELOADED=1
    local f
    for f in _main_complete _complete _normal _first _setup _description \
        _tags _requested _wanted _all_labels _next_label _alternative \
        _call_program _command_names _path_commands _parameters _parameter \
        _jobs _autocd _suffix_alias_files _ignored _math _math_params \
        _default _files _path_files _dispatch _comp_locale; do
        [[ "${functions[$f]-}" == *'autoload -X'* ]] && autoload +X "$f" 2>/dev/null
    done
    return 0
}

_longe_autosuggest_capture_completion() {
    _longe_autosuggest_capture_setup
    zmodload zsh/parameter 2>/dev/null || return 0
    # vared 会让补全以为在编辑变量的值。去掉这个标记，按普通命令行补全。
    autoload +X _complete 2>/dev/null
    functions[_longe_original_complete]=$functions[_complete]
    _complete() {
        unset 'compstate[vared]'
        _longe_original_complete "$@"
    }
    zle -N longe-autosuggest-capture-completion _longe_autosuggest_capture_completion_widget
    bindkey '^I' longe-autosuggest-capture-completion
    vared _LONGE_AUTOSUGGEST_CAPTURE_LINE
}

_longe_autosuggest_strategy_completion() {
    emulate -L zsh
    setopt EXTENDED_GLOB
    [[ -z "$BUFFER" ]] && return 0
    [[ -n "$LONGE_AUTOSUGGEST_COMPLETION_IGNORE" && "$BUFFER" == $~LONGE_AUTOSUGGEST_COMPLETION_IGNORE ]] && return 0
    # 没有 compinit 就没有可捕获的补全系统。
    # whence 在 compdef 缺席时还会搜索慢 PATH；autoload 存根也不等于已 compinit。
    (( $+functions[compdef] )) || return 0
    [[ -n "${widgets[(r)completion:.complete-word:_main_complete]}" ]] || return 0
    zmodload zsh/zpty 2>/dev/null || return 0
    zmodload zsh/datetime 2>/dev/null
    zmodload zsh/zselect 2>/dev/null

    local name="${LONGE_AUTOSUGGEST_COMPLETIONS_PTY_NAME}" line='' chunk=''
    zpty -d "$name" 2>/dev/null
    typeset -g _LONGE_AUTOSUGGEST_CAPTURE_LINE="$BUFFER"
    zpty "$name" _longe_autosuggest_capture_completion 2>/dev/null || return 0
    zpty -w -n "$name" $'\t' 2>/dev/null
    {
        local -F budget=$(( ${LONGE_AUTOSUGGEST_COMPLETION_TIMEOUT_MS:-500} / 1000.0 ))
        local -F t0=${EPOCHREALTIME:-0}
        local -i spins=0
        while :; do
            # -t：无数据立即返回 1；有数据时读到模式或当前可读为止。
            if zpty -rt "$name" chunk $'*\0*\0' 2>/dev/null; then
                line+="$chunk"
                [[ "$line" == *$'\0'*$'\0'* ]] && break
            elif (( $+builtins[zselect] )); then
                zselect -t 1 2>/dev/null   # 10ms，不 fork
            fi
            if [[ -n "$EPOCHREALTIME" ]]; then
                (( EPOCHREALTIME - t0 >= budget )) && break
            else
                (( ++spins >= 50 )) && break
            fi
        done
    } always {
        zpty -d "$name" 2>/dev/null
    }
    [[ "$line" == *$'\0'*$'\0'* ]] || return 0

    # 取前两个 NUL 之间的内容（旧版 zsh 第二个 NUL 后可能有残字节）。
    local completed="${${(@0)line}[2]}"
    # 整条拒绝控制字符，不能剔除后拼出另一个命令。NUL 是捕获帧的定界符。
    [[ "$completed" == *[$'\x01'-$'\x1f'$'\x7f']* ]] && return 0
    # 只接受「严格延长当前 BUFFER」的结果：补全改写了已输入部分时不出灰字。
    [[ "$completed" == "$BUFFER"?* ]] || return 0
    suggestion="${completed#"$BUFFER"}"
}

# -----------------------------------------------------------------------------
# strategy: model — S-48, only listed after the user turned it on
# -----------------------------------------------------------------------------
_longe_autosuggest_strategy_model() {
    local reply
    _longe_model_suggestion "$BUFFER"
    suggestion="$reply"
}

# -----------------------------------------------------------------------------
# fetch + refresh (invoked by the wrapped editing widgets)
# -----------------------------------------------------------------------------
# $@: the sources to try, in order.
_longe_autosuggest_fetch() {
    suggestion=""
    _LONGE_AUTOSUGGEST_SOURCE=""
    # 上游同款：空 buffer 不取建议——否则 history 策略的模式退化为 `*`，
    # 退格删空后会把最近一条历史整行显示成灰字。
    (( $#BUFFER )) || return 0
    [[ -n "$LONGE_AUTOSUGGEST_BUFFER_MAX_SIZE" && "$#BUFFER" -gt "$LONGE_AUTOSUGGEST_BUFFER_MAX_SIZE" ]] && return 0
    local strategy fn
    for strategy in "$@"; do
        fn="_longe_autosuggest_strategy_${strategy}"
        (( $+functions[$fn] )) || continue
        "$fn"
        # POSTDISPLAY 原样显示，拒绝整条 C0/DEL 建议并继续下一个策略。
        # zsh 标量可承载 NUL；清理字符会把候选改成另一条命令。
        if [[ -n "$suggestion" && "$suggestion" == *[$'\x00'-$'\x1f'$'\x7f']* ]]; then
            suggestion=""
            continue
        fi
        [[ -n "$suggestion" ]] && { _LONGE_AUTOSUGGEST_SOURCE="$strategy"; break; }
    done
}

_longe_autosuggest_async_cancel() {
    if [[ -n "$_LONGE_AUTOSUGGEST_ASYNC_FD" ]] && { true <&$_LONGE_AUTOSUGGEST_ASYNC_FD } 2>/dev/null; then
        zle -F "$_LONGE_AUTOSUGGEST_ASYNC_FD" 2>/dev/null
        exec {_LONGE_AUTOSUGGEST_ASYNC_FD}<&-
    fi
    # End the subshell too, or a paused model request would still go out for text already replaced.
    [[ -n "$_LONGE_AUTOSUGGEST_ASYNC_PID" ]] && builtin kill -TERM $_LONGE_AUTOSUGGEST_ASYNC_PID 2>/dev/null
    unset _LONGE_AUTOSUGGEST_ASYNC_FD _LONGE_AUTOSUGGEST_ASYNC_PID
}

_longe_autosuggest_async_response() {
    emulate -L zsh
    local fd="$1" line=""
    # 取消后的回调不能发布旧请求；清理与读取只属于当前请求。
    [[ "$fd" == "$_LONGE_AUTOSUGGEST_ASYNC_FD" ]] || return 0
    local -i frame_ok=0
    IFS='' read -r -d $'\0' -u "$fd" line 2>/dev/null && frame_ok=1
    zle -F "$fd" 2>/dev/null
    exec {fd}<&-
    unset _LONGE_AUTOSUGGEST_ASYNC_FD _LONGE_AUTOSUGGEST_ASYNC_PID
    (( frame_ok )) || return 0
    (( $+_LONGE_AUTOSUGGEST_DISABLED )) && return 0
    (( $#BUFFER )) || return 0
    local -i KEYS_QUEUED_COUNT
    (( ${PENDING:-0} > 0 || ${KEYS_QUEUED_COUNT:-0} > 0 )) && return 0
    local src="${line%%$'\x1f'*}"
    local sug="${line#*$'\x1f'}"
    # 独立守住异步发布边界；不能只依赖子进程的 fetch 门禁。
    [[ "$sug" == *[$'\x00'-$'\x1f'$'\x7f']* ]] && return 0
    if [[ -n "$sug" && "$src" != "$line" ]]; then
        _longe_autosuggest_highlight_reset
        _LONGE_AUTOSUGGEST_SOURCE="$src"
        POSTDISPLAY="$sug"
        _LONGE_AUTOSUGGEST_LAST_POSTDISPLAY="$sug"
        _longe_autosuggest_highlight_apply
        zle -R
    fi
}

_longe_autosuggest_async_request() {
    _longe_autosuggest_async_cancel
    _LONGE_AUTOSUGGEST_FOR="$BUFFER"
    (( $#BUFFER )) || return 0
    sysopen -r -o cloexec -u _LONGE_AUTOSUGGEST_ASYNC_FD <(
        builtin print -r -- $sysparams[pid]
        local suggestion=""
        _longe_autosuggest_fetch "$@"
        builtin print -rn -- "${_LONGE_AUTOSUGGEST_SOURCE}"$'\x1f'"${suggestion}"$'\0'
    ) 2>/dev/null || return 0
    builtin read -r -u "$_LONGE_AUTOSUGGEST_ASYNC_FD" _LONGE_AUTOSUGGEST_ASYNC_PID
    # 普通 -F 函数在 widget 上下文外调用，读不到 BUFFER/POSTDISPLAY。
    # -w 让回调作为 widget 运行，响应边界的非空/积压/控制字符门禁才有意义。
    zle -F -w "$_LONGE_AUTOSUGGEST_ASYNC_FD" _longe_autosuggest_async_response 2>/dev/null
}

_longe_autosuggest_refresh() {
    # 保存编辑前的灰字供直接截短；每次编辑先取消旧异步请求，积压与截短路径
    # 也不能被迟到的旧响应覆盖。兼容 shim 不传参时正常完整刷新。
    local orig_buffer="${1-}" orig_post="${2-}"
    _longe_autosuggest_async_cancel
    if (( $+_LONGE_AUTOSUGGEST_DISABLED )); then
        _longe_autosuggest_clear
        return 0
    fi
    local -i KEYS_QUEUED_COUNT
    if (( ${PENDING:-0} > 0 || ${KEYS_QUEUED_COUNT:-0} > 0 )); then
        _longe_autosuggest_clear
        return 0
    fi
    # 照着灰字打时直接截短，不重新调用策略；保留实际来源。
    if (( $# >= 2 )) && [[ -n "$orig_post" && "$BUFFER" == "$orig_buffer"* ]]; then
        local typed="${BUFFER:$#orig_buffer}"
        if [[ -n "$typed" && "$orig_post" == "$typed"?* ]]; then
            _longe_autosuggest_highlight_reset
            POSTDISPLAY="${orig_post:$#typed}"
            _LONGE_AUTOSUGGEST_LAST_POSTDISPLAY="$POSTDISPLAY"
            _longe_autosuggest_highlight_apply
            return 0
        fi
    fi
    _longe_autosuggest_clear
    # 光标不在行尾时不取建议：灰字接在整行之后，行中编辑时只会误导。
    (( CURSOR == $#BUFFER )) || return 0
    # History is an in-memory lookup and answers in this key. The others wait in the background.
    local suggestion="" strategy
    local -a quick slow
    for strategy in "${LONGE_AUTOSUGGEST_STRATEGY[@]}"; do
        if [[ $strategy == (history|match_prev_cmd) && ${#slow} == 0 ]]; then quick+=($strategy)
        else slow+=($strategy); fi
    done
    _longe_autosuggest_fetch "${quick[@]}"
    if [[ -n "$suggestion" ]]; then
        POSTDISPLAY="$suggestion"
        _LONGE_AUTOSUGGEST_LAST_POSTDISPLAY="$suggestion"
        _longe_autosuggest_highlight_apply
    elif (( ${#slow} )) && zmodload zsh/system 2>/dev/null; then
        (( ${slow[(I)completion]} )) && _longe_autosuggest_capture_preload
        _longe_autosuggest_async_request "${slow[@]}"
    fi
    return 0
}

# -----------------------------------------------------------------------------
# widgets
# -----------------------------------------------------------------------------
# 接受：仅当光标在行尾且存在建议时才吞键；否则退回原生行为。
_longe_autosuggest_accept() {
    if [[ -z "$POSTDISPLAY" || $CURSOR -lt $#BUFFER ]]; then
        # 无建议：退回所绑按键的原生行为（Right → forward-char，End → end-of-line）。
        if [[ $WIDGET == longe-autosuggest-accept-end ]]; then
            zle .end-of-line
        else
            zle .forward-char
        fi
        return
    fi
    local buf="$BUFFER" sug="$POSTDISPLAY"
    _longe_autosuggest_clear
    BUFFER="$buf$sug"
    CURSOR=$#BUFFER
    zle -R
}

_longe_autosuggest_partial_accept() {
    if [[ -z "$POSTDISPLAY" || $CURSOR -lt $#BUFFER ]]; then
        zle .forward-word
        return
    fi
    # 旧版以空格开头的建议取到空词，按了没有反应。前导空格连同后面的词一起接受。
    local space="${POSTDISPLAY%%[^[:space:]]*}"
    local rest="${POSTDISPLAY#"$space"}"
    local word="$space${rest%%[[:space:]]*}"
    _longe_autosuggest_async_cancel
    BUFFER="$BUFFER$word"
    CURSOR=$#BUFFER
    POSTDISPLAY="${POSTDISPLAY#"$word"}"
    _LONGE_AUTOSUGGEST_LAST_POSTDISPLAY="$POSTDISPLAY"
    _longe_autosuggest_highlight_reset
    [[ -n "$POSTDISPLAY" ]] && _longe_autosuggest_highlight_apply
    zle -R
}

_longe_autosuggest_execute() {
    _longe_autosuggest_accept
    zle .accept-line
}

# 上游的 modify widget：编辑类按键先跑原 widget 再刷新——本实现由下方的
# widget 包装完成这件事，这里只留供用户自绑的兼容 shim。
_longe_autosuggest_modify() {
    _longe_autosuggest_refresh
}

_longe_autosuggest_toggle() {
    if (( $+_LONGE_AUTOSUGGEST_DISABLED )); then
        unset _LONGE_AUTOSUGGEST_DISABLED
    else
        typeset -g _LONGE_AUTOSUGGEST_DISABLED=1
        _longe_autosuggest_clear
    fi
}

# -----------------------------------------------------------------------------
# wrapping：上游方式——保留原 widget 实现，同名覆盖为先调原版再刷新。
# 列出的 widget 是「编辑后会改变 buffer」的最小集合；翻历史/导航不改 buffer，
# 不包装，建议保持到下一次编辑按键时再刷新。
# -----------------------------------------------------------------------------
typeset -ga _LONGE_AUTOSUGGEST_BOUND=(
    self-insert self-insert-unmeta
    backward-delete-char delete-char-or-list
    vi-backward-delete-char vi-delete-char
    backward-kill-word kill-word
    quoted-insert magic-space
)

# 上游 _zsh_autosuggest_bind_widget 的同构实现：通过 zsh/zleparameter 的
# $widgets hash 查询 widget 类别——`zle -l` 在 ZLE 上下文之外返回空，
# 不能拿来判断。builtin widget 用 `zle .name` 调原实现；user widget 先
# `zle -A` 复制出一份 widget 再按名调用——`zle` 只收 widget 名，直接拿
# user: 后的函数名喂它会在按键时报 "No such widget"。
_longe_autosuggest_bind_widget() {
    local widget=$1
    (( $+widgets[$widget] )) || return 0

    local saved="_longe_autosuggest_orig_$widget"
    # 幂等：post 被二次 source（.zshrc + eval / 手动 source）时，widget 已
    # 指向我们第一次的包装（user:_longe_autosuggest_orig_*）。没有这道守卫
    # 会再走 user:* 分支、把同名函数重定义成调用同名 widget——自指死结，
    # 之后每个按键都 "No such widget"、字符插不进 BUFFER。
    (( $+functions[$saved] )) && return 0

    case "${widgets[$widget]}" in
        builtin | builtin:*)
            # zsh 5.9 的 builtin widget 值是字面 'builtin'；旧版本曾用 'builtin:' 前缀。
            eval "$saved() { local _tas_ob=\"\$BUFFER\" _tas_op=\"\$POSTDISPLAY\"; zle .$widget -- \"\$@\"; local -i _tas_rv=\$?; _longe_autosuggest_refresh \"\$_tas_ob\" \"\$_tas_op\"; return _tas_rv; }"
            ;;
        user:*)
            # user widget：widgets[] 存 'user:<fn>'，但 `zle` 按 widget 名调用，
            # 不直接调函数。上游做法：`zle -A` 把原 widget 克隆到保留名，
            # 包装器里 `zle <克隆名>` 调原实现。
            local orig_widget="_longe_autosuggest_origw_$widget"
            zle -A "$widget" "$orig_widget" 2>/dev/null || return 0
            eval "$saved() { local _tas_ob=\"\$BUFFER\" _tas_op=\"\$POSTDISPLAY\"; zle $orig_widget -- \"\$@\"; local -i _tas_rv=\$?; _longe_autosuggest_refresh \"\$_tas_ob\" \"\$_tas_op\"; return _tas_rv; }"
            ;;
        *)
            return 0  # completion:/special 不动
            ;;
    esac
    zle -N "$widget" "$saved"
}

if zmodload zsh/zle 2>/dev/null && zmodload zsh/zleparameter 2>/dev/null; then
    for _longe_w in "${_LONGE_AUTOSUGGEST_BOUND[@]}"; do
        _longe_autosuggest_bind_widget "$_longe_w"
    done
    unset _longe_w
fi

# 旧版只包装编辑按键，翻历史、Tab 或粘贴换掉整行后，旧灰字会留在另一条命令后面，
# 按 → 就把两条拼在一起。重绘前核对一次：灰字不属于当前这一行就清掉，不在这里重新取。
_longe_autosuggest_pre_redraw() {
    [[ -n "$POSTDISPLAY$_LONGE_AUTOSUGGEST_ASYNC_FD" ]] || return 0
    [[ "$BUFFER" == "$_LONGE_AUTOSUGGEST_FOR" ]] && return 0
    _longe_autosuggest_async_cancel
    _longe_autosuggest_clear
}
# 回车只运行已输入的部分，未接受的灰字也不留在屏幕上。
_longe_autosuggest_line_finish() {
    _longe_autosuggest_async_cancel
    _longe_autosuggest_clear
}

if zmodload zsh/zle 2>/dev/null; then
    zle -N _longe_autosuggest_async_response
    zle -N longe-autosuggest-accept _longe_autosuggest_accept
    zle -N longe-autosuggest-accept-end _longe_autosuggest_accept
    zle -N longe-autosuggest-partial-accept _longe_autosuggest_partial_accept
    zle -N longe-autosuggest-execute _longe_autosuggest_execute
    zle -N longe-autosuggest-clear _longe_autosuggest_clear
    zle -N longe-autosuggest-modify _longe_autosuggest_modify
    zle -N longe-autosuggest-toggle _longe_autosuggest_toggle
    if autoload -Uz +X add-zle-hook-widget 2>/dev/null; then
        add-zle-hook-widget line-pre-redraw _longe_autosuggest_pre_redraw
        add-zle-hook-widget line-finish _longe_autosuggest_line_finish
    fi

    # --- default bindings ---------------------------------------------------
    # Right arrow (xterm/konsole/kitty) & End (常见序列)：accept-if-suggested
    # else fallback。不抢 ^E/^D/Delete 等正常按键。
    bindkey '^[[C' longe-autosuggest-accept 2>/dev/null
    bindkey '^[OC' longe-autosuggest-accept 2>/dev/null
    bindkey '^[[F' longe-autosuggest-accept-end 2>/dev/null   # rxvt End
    bindkey '^[OF' longe-autosuggest-accept-end 2>/dev/null   # xterm End
    bindkey '^[[4~' longe-autosuggest-accept-end 2>/dev/null  # some End variants
    bindkey '^[[8~' longe-autosuggest-accept-end 2>/dev/null
    # 按词接受只替换仍是默认含义的按键，用户自己的绑定不动。
    for _longe_key in '^[[1;3C' '^[[1;5C' '^[f'; do
        [[ "$(bindkey -- $_longe_key)" == *(undefined-key|forward-word) ]] &&
            bindkey -- $_longe_key longe-autosuggest-partial-accept
    done
    unset _longe_key
    # 不绑 '^['：ESC 是所有转义序列的前缀，抢走会弄坏方向键与 Alt 组合键。
fi

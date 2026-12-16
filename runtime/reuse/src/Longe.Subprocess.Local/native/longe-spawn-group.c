#define _POSIX_C_SOURCE 200809L
/* killpg 是 BSD 扩展：严格 POSIX 可见性下 glibc 不声明它（CI 上 -Werror 隐式声明即失败）。 */
#define _DEFAULT_SOURCE 1
/* macOS 同理：_POSIX_C_SOURCE 会隐去 RLIMIT_NPROC 等 BSD 项，显式恢复 Darwin 全可见性。 */
#if defined(__APPLE__)
#define _DARWIN_C_SOURCE 1
#endif

#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

// longe-spawn-group: native launch boundary for one detached process group.
// The helper stays alive as the process-group leader (supervisor) instead of
// exec'ing the command itself: the command runs as a same-group child while the
// supervisor keeps holding the published PID/PGID until the host closes the
// control socket. A bare PGID becomes reusable the moment the leader is reaped;
// keeping the leader alive is what makes a late kill(-pgid) either hit this
// group or fail with ESRCH, never signal an unrelated group that recycled the
// number. The command's exit is reported as one `exit:<code>` / `sig:<signo>`
// record over the control socket; if the host vanishes while the command is
// still running, the supervisor takes the whole group down before exiting.
//
// Resource envelope: the host passes LONGE_SPAWN_LIMITS as `;`-separated
// name=value pairs (cpu/as/nofile/nproc/core). The supervisor parses the spec
// before forking and removes it from the environment; the child applies each
// requested rlimit between fork and exec, so every ceiling lands before the
// payload binary is even located. A setrlimit failure travels back over the
// exec handshake pipe as a tagged stage record instead of a bare exec errno.
//
// Payload control channel: when the spawn requested SubprocessControlMode.Pipe,
// the host creates a socketpair and passes the child-end descriptor number via
// LONGE_SPAWN_CONTROL_FD. The supervisor moves that descriptor onto the fixed
// PAYLOAD_CONTROL_FD (7) before pipe() can claim the slot, forks, then drops its
// own copy — fd 7 belongs to the command alone, so channel EOF tracks the
// command's exit exactly. dup2 clears FD_CLOEXEC, which is precisely what lets
// the descriptor survive the payload's exec. The supervisor never reads or
// writes fd 7: the channel is a private wire between the command and the host.

#define PAYLOAD_CONTROL_FD 7

static int write_all(int fd, const char *buffer, size_t length)
{
    size_t written = 0;
    while (written < length) {
        ssize_t count = write(fd, buffer + written, length - written);
        if (count > 0) {
            written += (size_t)count;
            continue;
        }

        if (count < 0 && errno == EINTR) {
            continue;
        }

        return -1;
    }

    return 0;
}

static void report_failure(int fd, const char *stage, int error_number)
{
    char buffer[64];
    int length = snprintf(buffer, sizeof(buffer), "%s:%d\n", stage, error_number);
    if (length > 0 && (size_t)length < sizeof(buffer)) {
        (void)write_all(fd, buffer, (size_t)length);
    }
}

// The exec-handshake pipe carries one tagged status record on failure:
// stage 0 = execvp errno, stages 1..5 = the rlimit that refused. A clean exec
// closes the write end without a record, which is the success signal.
struct child_status
{
    int32_t stage;
    int32_t error;
};

#define LIMIT_COUNT 5

static const int limit_resources[LIMIT_COUNT] = {
    RLIMIT_CPU,
    RLIMIT_AS,
    RLIMIT_NOFILE,
    RLIMIT_NPROC,
    RLIMIT_CORE,
};

static const char *limit_names[LIMIT_COUNT] = {
    "cpu",
    "as",
    "nofile",
    "nproc",
    "core",
};

// Parses "cpu=N;as=N;nofile=N;nproc=N;core=N" (any subset, any order) into
// values[]; returns 0 on success. Unknown names, bad numbers and empty
// segments are all EINVAL — the host encodes this itself, so anything
// malformed is a protocol violation, never a user error to tolerate.
static int parse_limits(const char *spec, unsigned long long values[LIMIT_COUNT], int present[LIMIT_COUNT])
{
    char *copy = strdup(spec);
    if (copy == NULL) {
        return ENOMEM;
    }

    char *cursor = copy;
    while (*cursor != '\0') {
        char *segment = cursor;
        char *next = strchr(cursor, ';');
        if (next != NULL) {
            *next = '\0';
        }

        cursor = next == NULL ? segment + strlen(segment) : next + 1;
        if (*segment == '\0') {
            free(copy);
            return EINVAL;
        }

        char *equals = strchr(segment, '=');
        if (equals == NULL || equals == segment) {
            free(copy);
            return EINVAL;
        }

        *equals = '\0';
        int index = -1;
        for (int i = 0; i < LIMIT_COUNT; i++) {
            if (strcmp(segment, limit_names[i]) == 0) {
                index = i;
                break;
            }
        }

        if (index < 0) {
            free(copy);
            return EINVAL;
        }

        char *end = NULL;
        errno = 0;
        unsigned long long value = strtoull(equals + 1, &end, 10);
        if (errno != 0 || end == equals + 1 || *end != '\0') {
            free(copy);
            return EINVAL;
        }

        values[index] = value;
        present[index] = 1;
    }

    free(copy);
    return 0;
}

// Runs in the forked child before exec. Returns the 1-based limit index that
// failed (for the tagged status record), or 0 when every requested ceiling
// landed.
static int apply_limits(const unsigned long long values[LIMIT_COUNT], const int present[LIMIT_COUNT], int *error_out)
{
    for (int i = 0; i < LIMIT_COUNT; i++) {
        if (!present[i]) {
            continue;
        }

        // soft 与 hard 一起压到请求值：降 hard 不需要特权，且 payload 之后
        // 无法再把 ceiling 抬回去。
        struct rlimit limit;
        limit.rlim_cur = (rlim_t)values[i];
        limit.rlim_max = (rlim_t)values[i];
        if (setrlimit(limit_resources[i], &limit) != 0) {
            *error_out = errno;
            return i + 1;
        }
    }

    return 0;
}

static const char *child_stage_name(int32_t stage)
{
    if (stage >= 1 && stage <= LIMIT_COUNT) {
        static char name[24];
        (void)snprintf(name, sizeof(name), "rlimit-%s", limit_names[stage - 1]);
        return name;
    }

    return "exec";
}

static int connect_startup_socket(const char *path)
{
    struct sockaddr_un address;
    memset(&address, 0, sizeof(address));
    address.sun_family = AF_UNIX;
    size_t path_length = strlen(path);
    if (path_length >= sizeof(address.sun_path)) {
        errno = ENAMETOOLONG;
        return -1;
    }

    memcpy(address.sun_path, path, path_length + 1);
    socklen_t address_length = (socklen_t)(offsetof(struct sockaddr_un, sun_path) + path_length + 1);
#if defined(__APPLE__)
    address.sun_len = (unsigned char)address_length;
#endif

    int socket_fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (socket_fd < 0) {
        return -1;
    }

    int connected;
    do {
        connected = connect(socket_fd, (struct sockaddr *)&address, address_length);
    } while (connected != 0 && errno == EINTR);
    if (connected != 0) {
        int error_number = errno;
        close(socket_fd);
        errno = error_number;
        return -1;
    }

    return socket_fd;
}

static void reap_child(pid_t child)
{
    int status;
    while (waitpid(child, &status, 0) < 0 && errno == EINTR) {
    }
}

static void on_child_exited(int signal_number)
{
    (void)signal_number;
}

// Job-style interrupts (e.g. Jobs.Local SIGINT) target the public ProcessId,
// which is the supervisor. Forward them to the command so graceful interrupt
// semantics survive the extra process layer; the supervisor itself must stay
// alive, or the group identity fence would die with it.
static volatile sig_atomic_t command_pid;

static void forward_to_command(int signal_number)
{
    if (command_pid > 0) {
        kill(command_pid, signal_number);
    }
}

static int take_down_group_and_exit(pid_t child)
{
    // The host is gone: nobody will terminate the tree anymore. Reap the direct
    // child first so it cannot be reparented mid-teardown, then signal the whole
    // group (which includes this supervisor) so nothing outlives the host.
    kill(child, SIGKILL);
    reap_child(child);
    killpg(getpgrp(), SIGKILL);
    return 70;
}

int main(int argc, char **argv)
{
    if (argc < 3) {
        return 64;
    }

    int control_fd = connect_startup_socket(argv[1]);
    if (control_fd < 0) {
        return 70;
    }

    // The control channel must not leak into the command across its exec.
    if (fcntl(control_fd, F_SETFD, FD_CLOEXEC) != 0) {
        report_failure(control_fd, "startup-fd", errno);
        return 70;
    }

    if (setpgid(0, 0) != 0) {
        report_failure(control_fd, "setpgid", errno);
        return 70;
    }

    unsigned long long limit_values[LIMIT_COUNT] = {0};
    int limit_present[LIMIT_COUNT] = {0};
    const char *limit_spec = getenv("LONGE_SPAWN_LIMITS");
    if (limit_spec != NULL) {
        int parse_error = parse_limits(limit_spec, limit_values, limit_present);
        // The spec must never reach the payload environment regardless of outcome.
        unsetenv("LONGE_SPAWN_LIMITS");
        if (parse_error != 0) {
            report_failure(control_fd, "rlimit-parse", parse_error);
            return 70;
        }
    }

    // The payload control descriptor arrives already open (socketpair fds are
    // not CLOEXEC) with its number passed in the environment. It must occupy
    // the fixed fd 7 before pipe() below can claim that slot; fd 7 may be
    // holding the startup socket, which then relocates out of the way first.
    int payload_fd = -1;
    const char *payload_control = getenv("LONGE_SPAWN_CONTROL_FD");
    if (payload_control != NULL) {
        // 与 LONGE_SPAWN_LIMITS 同理：坐标绝不进入载荷环境。
        unsetenv("LONGE_SPAWN_CONTROL_FD");
        char *end = NULL;
        errno = 0;
        long parsed = strtol(payload_control, &end, 10);
        if (errno != 0 || end == payload_control || *end != '\0'
            || parsed < 0 || parsed > INT32_MAX) {
            report_failure(control_fd, "control-fd", EINVAL);
            return 70;
        }

        payload_fd = (int)parsed;
        if (payload_fd == control_fd || fcntl(payload_fd, F_GETFD) < 0) {
            report_failure(control_fd, "control-fd", errno != 0 ? errno : EBADF);
            return 70;
        }
    }

    if (payload_fd >= 0) {
        if (control_fd == PAYLOAD_CONTROL_FD) {
            int moved = fcntl(control_fd, F_DUPFD_CLOEXEC, PAYLOAD_CONTROL_FD + 1);
            if (moved < 0) {
                report_failure(control_fd, "control-fd", errno);
                return 70;
            }

            control_fd = moved;
        }

        if (payload_fd != PAYLOAD_CONTROL_FD) {
            if (dup2(payload_fd, PAYLOAD_CONTROL_FD) < 0) {
                report_failure(control_fd, "control-fd", errno);
                return 70;
            }

            close(payload_fd);
        } else if (fcntl(PAYLOAD_CONTROL_FD, F_SETFD, 0) < 0) {
            report_failure(control_fd, "control-fd", errno);
            return 70;
        }
    }

    int exec_pipe[2];
    if (pipe(exec_pipe) != 0) {
        report_failure(control_fd, "pipe", errno);
        return 70;
    }

    // A successful exec closes the write end, which is the exec-success signal.
    if (fcntl(exec_pipe[1], F_SETFD, FD_CLOEXEC) != 0) {
        report_failure(control_fd, "pipe-fd", errno);
        return 70;
    }

    // The signal chain must be armed BEFORE fork and command_pid recorded
    // immediately after: the command can print its readiness output while the
    // supervisor is still in the exec-handshake window (scheduler pressure can
    // stretch that window arbitrarily). A SIGINT that lands while the handler
    // is uninstalled or command_pid is still 0 is silently dropped — the
    // command then waits forever for an interrupt that will never be forwarded.
    // No SA_RESTART: SIGCHLD must interrupt the poll below. SIGINT is forwarded
    // to the command instead of killing the fence.
    struct sigaction child_action;
    memset(&child_action, 0, sizeof(child_action));
    child_action.sa_handler = on_child_exited;
    sigemptyset(&child_action.sa_mask);
    (void)sigaction(SIGCHLD, &child_action, NULL);

    struct sigaction interrupt_action;
    memset(&interrupt_action, 0, sizeof(interrupt_action));
    interrupt_action.sa_handler = forward_to_command;
    sigemptyset(&interrupt_action.sa_mask);
    (void)sigaction(SIGINT, &interrupt_action, NULL);

    pid_t child = fork();
    if (child < 0) {
        report_failure(control_fd, "fork", errno);
        return 70;
    }
    // Parent registers the child before it can possibly be signalled. In the
    // forked child this assigns 0, which keeps its inherited handler a no-op.
    command_pid = child;

    if (child == 0) {
        close(exec_pipe[0]);
        // The forked child carries a copy of the parent's forwarding handler;
        // restore the default disposition so the payload's exec boundary and
        // any pre-exec delivery behave like a fresh process (exec itself also
        // resets caught handlers, this just keeps the window honest).
        (void)signal(SIGINT, SIG_DFL);
        // The envelope lands between fork and exec: every ceiling is a hard+soft
        // rlimit on the child before the payload binary is even located.
        int limit_error = 0;
        int failed_stage = apply_limits(limit_values, limit_present, &limit_error);
        if (failed_stage != 0) {
            struct child_status limit_status = { failed_stage, limit_error };
            (void)write_all(exec_pipe[1], (const char *)&limit_status, sizeof(limit_status));
            _exit(70);
        }

        execvp(argv[2], &argv[2]);
        int exec_error = errno;
        struct child_status exec_status = { 0, exec_error };
        (void)write_all(exec_pipe[1], (const char *)&exec_status, sizeof(exec_status));
        _exit(exec_error == ENOENT ? 127 : 126);
    }

    close(exec_pipe[1]);

    // The supervisor drops its copy of the payload channel: fd 7 belongs to the
    // command alone, so the host observes channel EOF exactly at command exit.
    if (payload_fd >= 0) {
        close(PAYLOAD_CONTROL_FD);
    }

    // Detach the supervisor from the command's stdio pipes so output drains
    // observe EOF when the command tree exits, even though the supervisor
    // keeps lingering as the group identity fence. Failure is a startup
    // failure: keeping the pipes would deadlock the host's output drains
    // against the unreleased fence.
    int devnull = open("/dev/null", O_RDWR);
    if (devnull < 0
        || dup2(devnull, STDIN_FILENO) < 0
        || dup2(devnull, STDOUT_FILENO) < 0
        || dup2(devnull, STDERR_FILENO) < 0) {
        int stdio_error = errno;
        report_failure(control_fd, "startup-stdio", stdio_error);
        kill(child, SIGKILL);
        reap_child(child);
        return 70;
    }

    if (devnull > STDERR_FILENO) {
        close(devnull);
    }

    struct child_status child_status;
    memset(&child_status, 0, sizeof(child_status));
    ssize_t handshake;
    size_t handshake_bytes = 0;
    while (handshake_bytes < sizeof(child_status)) {
        handshake = read(
            exec_pipe[0],
            (char *)&child_status + handshake_bytes,
            sizeof(child_status) - handshake_bytes);
        if (handshake > 0) {
            handshake_bytes += (size_t)handshake;
            continue;
        }

        if (handshake < 0 && errno == EINTR) {
            continue;
        }

        break;
    }

    close(exec_pipe[0]);
    if (handshake_bytes == sizeof(child_status)) {
        report_failure(control_fd, child_stage_name(child_status.stage), child_status.error);
        reap_child(child);
        return 70;
    }

    if (handshake_bytes != 0 || handshake < 0) {
        // The exec handshake itself failed or arrived truncated: the command's
        // state is unknown, so fail closed instead of reporting a
        // possibly-failed exec as started.
        report_failure(control_fd, "exec-handshake", handshake < 0 ? errno : EIO);
        kill(child, SIGKILL);
        reap_child(child);
        return 70;
    }

    // Handlers and command_pid were armed before fork: the published ProcessId
    // is never observable without forwarding live.
    if (write_all(control_fd, "ok\n", 3) != 0) {
        return take_down_group_and_exit(child);
    }

    int status = 0;
    for (;;) {
        pid_t observed;
        do {
            observed = waitpid(child, &status, WNOHANG);
        } while (observed < 0 && errno == EINTR);
        if (observed == child) {
            break;
        }

        if (observed < 0) {
            return take_down_group_and_exit(child);
        }

        struct pollfd watch;
        memset(&watch, 0, sizeof(watch));
        watch.fd = control_fd;
        watch.events = POLLIN;
        int ready = poll(&watch, 1, -1);
        if (ready < 0) {
            if (errno == EINTR) {
                continue;
            }

            return take_down_group_and_exit(child);
        }

        if (ready > 0) {
            char probe;
            ssize_t available = recv(control_fd, &probe, 1, MSG_PEEK);
            if (available == 0) {
                return take_down_group_and_exit(child);
            }

            if (available < 0 && errno != EINTR && errno != EAGAIN) {
                return take_down_group_and_exit(child);
            }

            // The host never writes on this channel; discard protocol violations.
            if (available > 0) {
                (void)recv(control_fd, &probe, 1, 0);
            }
        }
    }

    char record[32];
    int length;
    if (WIFEXITED(status)) {
        length = snprintf(record, sizeof(record), "exit:%d\n", WEXITSTATUS(status));
    } else if (WIFSIGNALED(status)) {
        length = snprintf(record, sizeof(record), "sig:%d\n", WTERMSIG(status));
    } else {
        length = snprintf(record, sizeof(record), "exit:%d\n", 126);
    }

    if (length <= 0 || write_all(control_fd, record, (size_t)length) != 0) {
        return take_down_group_and_exit(child);
    }

    // Hold the group identity until the host closes termination admission
    // (socket EOF); only then may the fence PID be freed for reuse.
    char buffer[16];
    for (;;) {
        ssize_t received = read(control_fd, buffer, sizeof(buffer));
        if (received > 0) {
            continue;
        }

        if (received < 0 && errno == EINTR) {
            continue;
        }

        break;
    }

    return 0;
}

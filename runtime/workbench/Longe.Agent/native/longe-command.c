// S-9, R-22 (#308), M18 D-115 (#428). Adapted from Longe.Subprocess.Local's longe-spawn-group
// at 3e2810d3. Noninteractive commands need no socket or inherited control fd.
// stdin belongs to the host, stdout carries both command streams, stderr carries
// only the supervisor's startup and teardown records. The child never owns it.
#define _POSIX_C_SOURCE 200809L
#if defined(__linux__)
#define _GNU_SOURCE 1
#endif
#if defined(__APPLE__)
#define _DARWIN_C_SOURCE 1
#endif
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/select.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>
#if defined(__linux__)
#include <sys/prctl.h>
#include <sys/sysmacros.h>
#else
#include <sys/sysctl.h>
#endif
#include "command-sandbox.h"

static int failure(int error)
{
    dprintf(STDERR_FILENO, "error:%d\n", error);
    return 125;
}

// ProcessStartInfo already changed directory. Check that exact object and,
// for a scoped command, the approved project root before any side effect.
static int matches_directory(const char *expected, const char *root, const char *identity)
{
    struct stat st;
    if (stat(".", &st) < 0 || !matches_identity(&st, expected)) return 0;
    if (!*root) return !*identity;
    char cwd[PATH_MAX], actual[PATH_MAX];
    if (!getcwd(cwd, sizeof(cwd)) || !realpath(root, actual) || strcmp(root, actual) != 0 ||
        !strcmp(root, "/") || lstat(root, &st) != 0 || !S_ISDIR(st.st_mode) || !matches_identity(&st, identity)) return 0;
    size_t len = strlen(root);
    return strncmp(cwd, root, len) == 0 && (cwd[len] == '\0' || cwd[len] == '/');
}

static void child_exited(int signo) { (void)signo; }

// Inherited SIG_IGN survives execve; restore default dispositions so a daemon or
// background host does not silently suppress SIGHUP/SIGINT/SIGPIPE inside commands.
static int reset_signals(void)
{
    static const int handled[] = {
        SIGHUP, SIGINT, SIGQUIT, SIGPIPE, SIGALRM, SIGTERM,
        SIGUSR1, SIGUSR2, SIGCHLD, SIGTSTP, SIGTTIN, SIGTTOU
    };
    for (size_t i = 0; i < sizeof(handled) / sizeof(handled[0]); i++) {
        if (signal(handled[i], SIG_DFL) == SIG_ERR) return 0;
    }
    return 1;
}

static void launch(
    int status_fd,
    char **base_argv,
    const char *const *deny_reads,
    size_t deny_count,
    const sigset_t *unblocked)
{
    int input = open("/dev/null", O_RDONLY);
    int error = 0;
    if (input >= 0 && setpgid(0, 0) == 0 && dup2(input, STDIN_FILENO) == STDIN_FILENO &&
        dup2(STDOUT_FILENO, STDERR_FILENO) == STDERR_FILENO &&
        reset_signals() && sigprocmask(SIG_SETMASK, unblocked, NULL) == 0) {
        close(input);
        char tmp[PATH_MAX];
        int need_sandbox = (*base_argv[1] != '\0') || deny_count > 0;
        if (need_sandbox && (!temporary_directory(tmp) ||
            !restrict_sandbox(base_argv[1], base_argv[2], tmp, deny_reads, deny_count))) {
            error = -1;
        } else {
            execv(base_argv[3], base_argv + 3);
        }
    }
    if (!error) error = errno;
    while (write(status_fd, &error, sizeof(error)) < 0 && errno == EINTR) { }
    _exit(125);
}

// Leave the leader waitable until the last group signal. A PID can only be
// recycled after waitpid, so even a shell that exits immediately is a fence.
static int finish(pid_t child, int *result)
{
    int signalled = kill(-child, SIGKILL) == 0 || errno == ESRCH;
#if defined(__APPLE__)
    // Darwin returns EPERM for a process group containing only a zombie.
    // Accept that condition only if no other member can be found.
    if (!signalled && errno == EPERM) {
        int keys[] = { CTL_KERN, KERN_PROC, KERN_PROC_PGRP, child };
        struct kinfo_proc member;
        size_t size = sizeof(member);
        signalled = sysctl(keys, 4, &member, &size, NULL, 0) == 0 &&
                    (size == 0 || (size == sizeof(member) && member.kp_proc.p_pid == child));
    }
#endif
    // Also handles cancellation in the window before the child set its PGID.
    if (kill(child, SIGKILL) < 0 && errno != ESRCH) signalled = 0;
    pid_t reaped;
    do reaped = waitpid(child, result, 0); while (reaped < 0 && errno == EINTR);
    if (reaped != child) return 0;
#if defined(__linux__)
    // Reap orphaned grandchildren in our group even if PID 1 would not.
    do reaped = waitpid(-child, NULL, 0); while (reaped > 0 || errno == EINTR);
    if (errno != ECHILD) return 0;
#endif
    return signalled;
}

// SIGCHLD is blocked except inside pselect. No exit can be lost between
// checking waitid and sleeping. EOF on stdin includes a crashed host.
static int monitor(pid_t child, const sigset_t *unblocked)
{
    enum { RUNNING, PAUSING, PAUSED } state = RUNNING;
    for (;;) {
        siginfo_t info = {0};
        if (waitid(P_PID, (id_t)child, &info, WEXITED | WSTOPPED | WNOHANG | WNOWAIT) < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        if (info.si_pid == child && (info.si_code == CLD_EXITED || info.si_code == CLD_KILLED ||
                                     info.si_code == CLD_DUMPED)) return 0;
        if (state == PAUSING && info.si_pid == child && info.si_code == CLD_STOPPED) {
            state = PAUSED;
            if (dprintf(STDERR_FILENO, "paused\n") < 0) return 0;
        }
        fd_set readers;
        FD_ZERO(&readers);
        FD_SET(STDIN_FILENO, &readers);
        if (pselect(1, &readers, NULL, NULL, NULL, unblocked) < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        char control;
        if (read(STDIN_FILENO, &control, 1) != 1) return 0;
        if (control == 'P' && state == RUNNING && kill(-child, SIGSTOP) == 0) {
            state = PAUSING;
        } else if (control == 'R' && state == PAUSED && kill(-child, SIGCONT) == 0) {
            state = RUNNING;
            if (dprintf(STDERR_FILENO, "resumed\n") < 0) return 0;
        } else return 0;
    }
}

int main(int argc, char **argv)
{
    if (argc == 2 && !strcmp(argv[1], "--probe")) return probe_sandbox();
    if (argc == 3 && !strcmp(argv[1], "--probe-read-deny")) return probe_read_deny(argv[2]);

    const char *deny_reads[MAX_DENY_READS];
    size_t deny_count = 0;
    int idx = 1;
    while (idx + 1 < argc && !strcmp(argv[idx], "--deny-read")) {
        if (deny_count >= MAX_DENY_READS || argv[idx + 1][0] != '/') return failure(EINVAL);
        deny_reads[deny_count++] = argv[idx + 1];
        idx += 2;
    }

    int rem = argc - idx;
    char **base = argv + idx;
    if (rem < 4 || base[3][0] != '/') return failure(EINVAL);
    if (!matches_directory(base[0], base[1], base[2])) {
        dprintf(STDERR_FILENO, "cwd\n");
        return 125;
    }
    // No external process can enter a process group in our private session.
    if (setsid() < 0) return failure(errno);
#if defined(__linux__)
    if (prctl(PR_SET_CHILD_SUBREAPER, 1) < 0) return failure(errno);
#endif
    sigset_t mask, unblocked;
    sigemptyset(&mask);
    sigaddset(&mask, SIGCHLD);
    sigemptyset(&unblocked);
    struct sigaction action = {0};
    action.sa_handler = child_exited;
    sigemptyset(&action.sa_mask);
    if (signal(SIGPIPE, SIG_IGN) == SIG_ERR || sigaction(SIGCHLD, &action, NULL) < 0 ||
        sigprocmask(SIG_SETMASK, &mask, NULL) < 0) return failure(errno);

    int pipefd[2];
    if (pipe(pipefd) < 0 || fcntl(pipefd[1], F_SETFD, FD_CLOEXEC) < 0) return failure(errno);
    pid_t child = fork();
    if (child < 0) return failure(errno);
    if (child == 0) {
        close(pipefd[0]);
        launch(pipefd[1], base, deny_reads, deny_count, &unblocked);
    }
    close(pipefd[1]);
    close(STDOUT_FILENO);
    int error = 0, result = 0;
    ssize_t size;
    do size = read(pipefd[0], &error, sizeof(error)); while (size < 0 && errno == EINTR);
    close(pipefd[0]);
    if (size != 0) {
        finish(child, &result);
        if (size == sizeof(error) && error == -1) {
            dprintf(STDERR_FILENO, "sandbox\n");
            return 125;
        }
        return failure(size == sizeof(error) ? error : EIO);
    }
    int observed = dprintf(STDERR_FILENO, "ok\n") > 0 && monitor(child, &unblocked) == 0;
    if (!finish(child, &result) || !observed) return 125;
    if (!WIFEXITED(result) && !WIFSIGNALED(result)) return 125;
    dprintf(STDERR_FILENO, "done\n");
    return WIFEXITED(result) ? WEXITSTATUS(result) : 128 + WTERMSIG(result);
}

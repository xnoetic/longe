/*
 * longe-landlock-run: Linux Landlock (ABI >= 3) self-restrict-then-exec launcher.
 *
 * Applies prctl(PR_SET_NO_NEW_PRIVS = 38, 1, 0, 0, 0) plus a kernel Landlock
 * ruleset over the declared --ro and --rw filesystem paths, optional TCP
 * bind/connect denial (--deny-net on ABI >= 4), and abstract-UNIX-socket /
 * cross-domain signal scoping (on ABI >= 6), then execvp's the wrapped command
 * so the command and all descendant processes inherit the Landlock domain.
 *
 * Fail-closed: if Landlock is unavailable, the detected kernel ABI is below 3
 * (LANDLOCK_ACCESS_FS_TRUNCATE required), any rule path cannot be opened, or
 * ruleset creation/enforcement fails, exits 125 with a `landlock-run: ...`
 * diagnostic on stderr WITHOUT executing the command.
 */

#if !defined(__linux__)
#error "longe-landlock-run.c must be compiled targeting Linux (__linux__)"
#endif

#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

struct landlock_ruleset_attr {
    uint64_t handled_access_fs;
    uint64_t handled_access_net;
    uint64_t scoped;
};

struct landlock_path_beneath_attr {
    uint64_t allowed_access;
    int32_t parent_fd;
} __attribute__((packed));

#define LANDLOCK_CREATE_RULESET_VERSION (1U << 0)
#define LANDLOCK_RULE_PATH_BENEATH 1

#define LL_FS_EXECUTE     (UINT64_C(1) << 0)  /* ABI 1 */
#define LL_FS_WRITE_FILE  (UINT64_C(1) << 1)
#define LL_FS_READ_FILE   (UINT64_C(1) << 2)
#define LL_FS_READ_DIR    (UINT64_C(1) << 3)
#define LL_FS_REMOVE_DIR  (UINT64_C(1) << 4)
#define LL_FS_REMOVE_FILE (UINT64_C(1) << 5)
#define LL_FS_MAKE_CHAR   (UINT64_C(1) << 6)
#define LL_FS_MAKE_DIR    (UINT64_C(1) << 7)
#define LL_FS_MAKE_REG    (UINT64_C(1) << 8)
#define LL_FS_MAKE_SOCK   (UINT64_C(1) << 9)
#define LL_FS_MAKE_FIFO   (UINT64_C(1) << 10)
#define LL_FS_MAKE_BLOCK  (UINT64_C(1) << 11)
#define LL_FS_MAKE_SYM    (UINT64_C(1) << 12)
#define LL_FS_REFER       (UINT64_C(1) << 13) /* ABI 2 */
#define LL_FS_TRUNCATE    (UINT64_C(1) << 14) /* ABI 3 */
#define LL_FS_IOCTL_DEV   (UINT64_C(1) << 15) /* ABI 5 */

#define LL_NET_BIND_TCP    (UINT64_C(1) << 0) /* ABI 4 */
#define LL_NET_CONNECT_TCP (UINT64_C(1) << 1) /* ABI 4 */

#define LL_SCOPE_ABSTRACT_UNIX_SOCKET (UINT64_C(1) << 0) /* ABI 6 */
#define LL_SCOPE_SIGNAL               (UINT64_C(1) << 1) /* ABI 6 */

#define LL_ABI1_MASK (LL_FS_REFER - 1)
#define MIN_ABI 3L
#define MAX_ABI 6L

#ifndef PR_SET_NO_NEW_PRIVS
#define PR_SET_NO_NEW_PRIVS 38
#endif

/* Unified Linux syscall numbers (identical on x86_64 and aarch64). */
#ifndef __NR_landlock_create_ruleset
#define __NR_landlock_create_ruleset 444
#endif
#ifndef __NR_landlock_add_rule
#define __NR_landlock_add_rule 445
#endif
#ifndef __NR_landlock_restrict_self
#define __NR_landlock_restrict_self 446
#endif

#define EXIT_LAUNCHER_FAILURE 125

struct cli {
    int probe;
    int deny_net;
    const char **ro;
    size_t ro_count;
    const char **rw;
    size_t rw_count;
    char **command;
};

static int fail(const char *prefix, const char *detail)
{
    if (detail == NULL) {
        fprintf(stderr, "landlock-run: %s\n", prefix);
    } else {
        fprintf(stderr, "landlock-run: %s: %s\n", prefix, detail);
    }
    return EXIT_LAUNCHER_FAILURE;
}

static int fail_usage(const char *message, const char *detail)
{
    fprintf(stderr, "landlock-run: usage error: %s%s\n", message, detail == NULL ? "" : detail);
    return EXIT_LAUNCHER_FAILURE;
}

static int parse(int argc, char **argv, struct cli *cli)
{
    cli->ro = calloc(argc > 0 ? (size_t)argc : 1, sizeof *cli->ro);
    cli->rw = calloc(argc > 0 ? (size_t)argc : 1, sizeof *cli->rw);
    if (cli->ro == NULL || cli->rw == NULL) {
        return fail("out of memory", NULL);
    }

    int index = 1;
    while (index < argc) {
        const char *arg = argv[index];
        if (strcmp(arg, "--probe") == 0) {
            if (argc != 2) {
                return fail_usage("--probe takes no other arguments", NULL);
            }
            cli->probe = 1;
            index += 1;
        } else if (strcmp(arg, "--deny-net") == 0) {
            cli->deny_net = 1;
            index += 1;
        } else if (strcmp(arg, "--ro") == 0 || strcmp(arg, "--rw") == 0) {
            if (index + 1 >= argc) {
                return fail_usage(arg, " requires a path");
            }
            if (strcmp(arg, "--ro") == 0) {
                cli->ro[cli->ro_count++] = argv[index + 1];
            } else {
                cli->rw[cli->rw_count++] = argv[index + 1];
            }
            index += 2;
        } else if (strcmp(arg, "--") == 0) {
            cli->command = &argv[index + 1];
            break;
        } else {
            return fail_usage("unknown argument: ", arg);
        }
    }

    if (!cli->probe && (cli->command == NULL || cli->command[0] == NULL)) {
        return fail_usage("missing `-- <argv>...` command", NULL);
    }
    return 0;
}

static uint64_t fs_mask_for_abi(long abi)
{
    uint64_t mask = LL_ABI1_MASK;
    if (abi >= 2) mask |= LL_FS_REFER;
    if (abi >= 3) mask |= LL_FS_TRUNCATE;
    if (abi >= 5) mask |= LL_FS_IOCTL_DEV;
    return mask;
}

static int add_rule(int ruleset_fd, const char *path, uint64_t access)
{
    int path_fd = open(path, O_PATH | O_CLOEXEC);
    if (path_fd < 0) {
        fprintf(stderr, "landlock-run: cannot open rule path: %s: %s\n", path, strerror(errno));
        return EXIT_LAUNCHER_FAILURE;
    }

    struct stat st;
    if (fstat(path_fd, &st) != 0) {
        int saved = errno;
        close(path_fd);
        fprintf(stderr, "landlock-run: cannot stat rule path: %s: %s\n", path, strerror(saved));
        return EXIT_LAUNCHER_FAILURE;
    }

    if (!S_ISDIR(st.st_mode)) {
        access &= LL_FS_EXECUTE | LL_FS_WRITE_FILE | LL_FS_READ_FILE | LL_FS_TRUNCATE | LL_FS_IOCTL_DEV;
    }

    struct landlock_path_beneath_attr attr = {
        .allowed_access = access,
        .parent_fd = path_fd
    };
    if (syscall(__NR_landlock_add_rule, ruleset_fd, LANDLOCK_RULE_PATH_BENEATH, &attr, 0) != 0) {
        int saved = errno;
        close(path_fd);
        return fail("landlock ruleset error", strerror(saved));
    }

    close(path_fd);
    return 0;
}

static int restrict_self(const struct cli *cli, long *detected_abi)
{
    long abi = syscall(__NR_landlock_create_ruleset, NULL, 0, LANDLOCK_CREATE_RULESET_VERSION);
    if (abi < 0) {
        return fail("landlock is not enforced by this kernel (ABI unsupported or disabled)", strerror(errno));
    }
    if (abi < MIN_ABI) {
        fprintf(
            stderr,
            "landlock-run: landlock ABI %ld is below minimum required ABI %ld (truncate required)\n",
            abi,
            MIN_ABI);
        return EXIT_LAUNCHER_FAILURE;
    }

    *detected_abi = abi;
    long effective_abi = abi < MAX_ABI ? abi : MAX_ABI;
    uint64_t handled_fs = fs_mask_for_abi(effective_abi);

    struct landlock_ruleset_attr attr;
    memset(&attr, 0, sizeof attr);
    attr.handled_access_fs = handled_fs;
    if (cli->deny_net && effective_abi >= 4) {
        attr.handled_access_net = LL_NET_BIND_TCP | LL_NET_CONNECT_TCP;
    }
    if (effective_abi >= 6) {
        attr.scoped = LL_SCOPE_ABSTRACT_UNIX_SOCKET | LL_SCOPE_SIGNAL;
    }

    size_t attr_size = sizeof(uint64_t);
    if (effective_abi >= 6) {
        attr_size = 3 * sizeof(uint64_t);
    } else if (effective_abi >= 4) {
        attr_size = 2 * sizeof(uint64_t);
    }

    int ruleset_fd = (int)syscall(__NR_landlock_create_ruleset, &attr, attr_size, 0);
    if (ruleset_fd < 0) {
        return fail("landlock ruleset error", strerror(errno));
    }

    const uint64_t read_side = LL_FS_EXECUTE | LL_FS_READ_FILE | LL_FS_READ_DIR;
    for (size_t i = 0; i < cli->ro_count; i++) {
        int code = add_rule(ruleset_fd, cli->ro[i], read_side & handled_fs);
        if (code != 0) {
            close(ruleset_fd);
            return code;
        }
    }
    for (size_t i = 0; i < cli->rw_count; i++) {
        int code = add_rule(ruleset_fd, cli->rw[i], handled_fs);
        if (code != 0) {
            close(ruleset_fd);
            return code;
        }
    }

    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0) {
        int saved = errno;
        close(ruleset_fd);
        return fail("prctl(PR_SET_NO_NEW_PRIVS) failed", strerror(saved));
    }
    if (syscall(__NR_landlock_restrict_self, ruleset_fd, 0) != 0) {
        int saved = errno;
        close(ruleset_fd);
        return fail("landlock_restrict_self failed", strerror(saved));
    }

    close(ruleset_fd);
    return 0;
}

int main(int argc, char **argv)
{
    struct cli cli = { 0 };
    int code = parse(argc, argv, &cli);
    if (code != 0) {
        return code;
    }

    if (cli.probe) {
        static const char *probe_root = "/";
        struct cli probe = { .ro = &probe_root, .ro_count = 1, .deny_net = 1 };
        long abi = 0;
        code = restrict_self(&probe, &abi);
        if (code != 0) {
            return code;
        }
        if (abi >= 4) {
            int sock = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
            if (sock >= 0) {
                struct sockaddr_in addr;
                memset(&addr, 0, sizeof addr);
                addr.sin_family = AF_INET;
                addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
                addr.sin_port = 0;
                int rc = bind(sock, (const struct sockaddr *)&addr, sizeof addr);
                int saved = errno;
                close(sock);
                if (rc == 0 || saved != EACCES) {
                    return fail("landlock TCP bind probe was not denied with EACCES", strerror(saved));
                }
            }
        }
        printf(
            "landlock: fully enforced (abi=%ld, tcp_denied=%d, ipc_scoped=%d)\n",
            abi,
            abi >= 4 ? 1 : 0,
            abi >= 6 ? 1 : 0);
        return 0;
    }

    long abi = 0;
    code = restrict_self(&cli, &abi);
    if (code != 0) {
        return code;
    }

    execvp(cli.command[0], cli.command);
    return fail("exec failed", strerror(errno));
}

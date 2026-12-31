// R-22 (#307). The workbench subset of Longe.Sandbox.Local at 3e2810d3.
// An allow-list of writes, no rules for network access or ordinary reads.
// Apply in the child immediately before exec, never in the host or supervisor.
#include <limits.h>
#include <stdlib.h>

static int matches_identity(const struct stat *st, const char *expected)
{
#if defined(__linux__)
    uint64_t dev = ((uint64_t)major(st->st_dev) << 32) | minor(st->st_dev);
#else
    uint64_t dev = (uint32_t)st->st_dev;
#endif
    char actual[34];
    snprintf(actual, sizeof(actual), "%016" PRIx64 ":%016" PRIx64, dev, (uint64_t)st->st_ino);
    return strcmp(actual, expected) == 0;
}

// Only OS-selected temporary areas. Never trust a caller's TMPDIR as a grant.
#if defined(__APPLE__)
#include <dlfcn.h>
static int temporary_directory(char tmp[PATH_MAX])
{
    char path[PATH_MAX];
    size_t n = confstr(_CS_DARWIN_USER_TEMP_DIR, path, sizeof(path));
    return n > 0 && n <= sizeof(path) && realpath(path, tmp) &&
           strncmp(tmp, "/private/var/folders/", 21) == 0 && strlen(tmp) > 2 &&
           strcmp(tmp + strlen(tmp) - 2, "/T") == 0;
}

static int restrict_writes(const char *project, const char *identity, const char *tmp)
{
    // SeatbeltProfile.Build adapted to a file-write-only contract. Pass roots
    // as data. Quotes and parentheses in a folder name cannot extend the policy.
    const char *profile = "(version 1)(allow default)(deny file-write*)"
        "(allow file-write* (literal \"/dev/null\") (subpath \"/private/tmp\")"
        " (subpath (param \"TMP\")) (subpath (param \"PROJECT\")))";
    const char *params[] = { "PROJECT", project, "TMP", tmp, NULL };
    typedef int (*apply_profile)(const char *, uint64_t, const char *const *, char **);
    apply_profile apply = (apply_profile)dlsym(RTLD_DEFAULT, "sandbox_init_with_parameters");
    struct stat st;
    if (!apply || apply(profile, 0, params, NULL) != 0) return 0;
    return identity == NULL || (lstat(project, &st) == 0 && S_ISDIR(st.st_mode) && matches_identity(&st, identity));
}
#elif defined(__linux__)
#include <sys/syscall.h>
// Same syscall numbers on Linux x86_64 and arm64. Support older libc headers.
#ifndef __NR_landlock_create_ruleset
#define __NR_landlock_create_ruleset 444
#define __NR_landlock_add_rule 445
#define __NR_landlock_restrict_self 446
#endif
static int temporary_directory(char tmp[PATH_MAX])
{
    return realpath("/tmp", tmp) && strcmp(tmp, "/tmp") == 0;
}

// Adapted from longe-landlock-run.c. ABI 3 is the first version that
// restricts truncation. File writes, removal, creation, reparenting and truncate
// are mediated. As in the original, ABI 5 adds IOCTL_DEV.
static int write_rule(int rules, const char *path, const char *identity, uint64_t rights, int directory)
{
    struct __attribute__((packed)) { uint64_t allowed_access; int32_t parent_fd; } rule;
    struct stat st;
    int fd = open(path, O_PATH | O_CLOEXEC | O_NOFOLLOW | (directory ? O_DIRECTORY : 0));
    if (fd < 0) return 0;
    rule.allowed_access = rights;
    rule.parent_fd = fd;
    int ok = fstat(fd, &st) == 0 && (directory ? S_ISDIR(st.st_mode) : S_ISCHR(st.st_mode)) &&
             (identity == NULL || matches_identity(&st, identity)) &&
             syscall(__NR_landlock_add_rule, rules, 1 /* PATH_BENEATH */, &rule, 0) == 0;
    close(fd);
    return ok;
}

static int restrict_writes(const char *project, const char *identity, const char *tmp)
{
    long abi = syscall(__NR_landlock_create_ruleset, NULL, 0, 1 /* VERSION */);
    if (abi < 3) return 0;
    const uint64_t file = (1ULL << 1) /* WRITE_FILE */ | (1ULL << 14) /* TRUNCATE */ |
                          (abi >= 5 ? (1ULL << 15) /* IOCTL_DEV */ : 0);
    // Bits 4..13 are REMOVE_DIR, REMOVE_FILE, MAKE_*, REFER.
    const uint64_t writes = file | ((1ULL << 14) - (1ULL << 4));
    int rules = (int)syscall(__NR_landlock_create_ruleset, &writes, sizeof(writes), 0);
    if (rules < 0) return 0;
    int ok = write_rule(rules, project, identity, writes, 1) &&
             (strcmp(project, tmp) == 0 || write_rule(rules, tmp, NULL, writes, 1)) &&
             write_rule(rules, "/dev/null", NULL, file, 0) &&
             prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) == 0 &&
             syscall(__NR_landlock_restrict_self, rules, 0) == 0;
    close(rules);
    return ok;
}
#endif

// Probe both sides of the policy with harmless device opens. No test bytes are
// written. A missing backend, failed installation or ineffective profile all fail.
static int probe_sandbox(void)
{
    char tmp[PATH_MAX];
    if (!temporary_directory(tmp)) return 1;
    int fd = open("/dev/zero", O_WRONLY);
    if (fd < 0) return 1;
    close(fd);
    if (!restrict_writes(tmp, NULL, tmp)) return 1;
    fd = open("/dev/zero", O_WRONLY);
    if (fd >= 0 || (errno != EPERM && errno != EACCES)) return 1;
    fd = open("/dev/null", O_WRONLY);
    if (fd < 0) return 1;
    close(fd);
    return puts(tmp) < 0;
}

// R-22 (#307), M18 D-115 (#428). The workbench subset of Longe.Sandbox.Local.
// Write allow-list plus explicit read/write deny paths for host credentials,
// vault-v1, owner.key, cli-admin.key, and systemd CREDENTIALS_DIRECTORY.
// Apply in the child immediately before exec, never in the host or supervisor.
#include <dirent.h>
#include <limits.h>
#include <stdlib.h>

#define MAX_DENY_READS 16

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

static int canonicalize_deny_path(const char *raw, char out[PATH_MAX])
{
    if (!raw || raw[0] != '/') return 0;
    if (realpath(raw, out) != NULL) return 1;
    const char *slash = strrchr(raw, '/');
    if (slash != NULL && slash != raw) {
        size_t dir_len = (size_t)(slash - raw);
        if (dir_len < PATH_MAX) {
            char dir_buf[PATH_MAX];
            memcpy(dir_buf, raw, dir_len);
            dir_buf[dir_len] = '\0';
            char real_dir[PATH_MAX];
            if (realpath(dir_buf, real_dir) != NULL) {
                int written = snprintf(out, PATH_MAX, "%s/%s", real_dir, slash + 1);
                return written > 0 && (size_t)written < PATH_MAX;
            }
        }
    }
    size_t len = strlen(raw);
    if (len == 0 || len >= PATH_MAX) return 0;
    memcpy(out, raw, len + 1);
    return 1;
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

static int restrict_sandbox(
    const char *project,
    const char *identity,
    const char *tmp,
    const char *const *deny_reads,
    size_t deny_count)
{
    // SeatbeltProfile.Build: pass all paths strictly as parameters so quotes/parentheses
    // in folder names can never extend or escape the policy.
    if (deny_count > MAX_DENY_READS) return 0;
    int has_project = project != NULL && *project != '\0';
    if (!has_project && deny_count == 0) return 1;

    char profile[4096];
    size_t pos = 0;
    int n = has_project
        ? snprintf(profile, sizeof(profile),
            "(version 1)(allow default)(deny file-write*)"
            "(allow file-write* (literal \"/dev/null\") (subpath \"/private/tmp\")"
            " (subpath (param \"TMP\")) (subpath (param \"PROJECT\")))")
        : snprintf(profile, sizeof(profile), "(version 1)(allow default)");
    if (n <= 0 || (size_t)n >= sizeof(profile)) return 0;
    pos = (size_t)n;

    char canon[MAX_DENY_READS][PATH_MAX];
    char param_names[MAX_DENY_READS][8];
    const char *params[(2 + MAX_DENY_READS) * 2 + 1];
    size_t p = 0;
    if (has_project) {
        params[p++] = "PROJECT";
        params[p++] = project;
        params[p++] = "TMP";
        params[p++] = tmp;
    }

    for (size_t i = 0; i < deny_count; i++) {
        if (!canonicalize_deny_path(deny_reads[i], canon[i])) return 0;
        snprintf(param_names[i], sizeof(param_names[i]), "DR%zu", i);
        n = snprintf(profile + pos, sizeof(profile) - pos,
            "(deny file-read* (subpath (param \"%s\")))"
            "(deny file-write* (subpath (param \"%s\")))",
            param_names[i], param_names[i]);
        if (n <= 0 || pos + (size_t)n >= sizeof(profile)) return 0;
        pos += (size_t)n;
        params[p++] = param_names[i];
        params[p++] = canon[i];
    }
    params[p] = NULL;

    typedef int (*apply_profile)(const char *, uint64_t, const char *const *, char **);
    apply_profile apply = (apply_profile)dlsym(RTLD_DEFAULT, "sandbox_init_with_parameters");
    struct stat st;
    if (!apply || apply(profile, 0, params, NULL) != 0) return 0;
    return !has_project || identity == NULL || *identity == '\0' ||
           (lstat(project, &st) == 0 && S_ISDIR(st.st_mode) && matches_identity(&st, identity));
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

static int add_landlock_rule(int rules, const char *path, const char *identity, uint64_t rights, int directory)
{
    struct __attribute__((packed)) { uint64_t allowed_access; int32_t parent_fd; } rule;
    struct stat st;
    int fd = open(path, O_PATH | O_CLOEXEC | O_NOFOLLOW | (directory ? O_DIRECTORY : 0));
    if (fd < 0) return 0;
    rule.allowed_access = rights;
    rule.parent_fd = fd;
    int ok = fstat(fd, &st) == 0 && (directory ? S_ISDIR(st.st_mode) : !S_ISDIR(st.st_mode) && !S_ISLNK(st.st_mode)) &&
             (identity == NULL || *identity == '\0' || matches_identity(&st, identity)) &&
             syscall(__NR_landlock_add_rule, rules, 1 /* PATH_BENEATH */, &rule, 0) == 0;
    close(fd);
    return ok;
}

static int path_contains_any_deny(const char *candidate, char canon[][PATH_MAX], size_t deny_count)
{
    size_t clen = strlen(candidate);
    for (size_t i = 0; i < deny_count; i++) {
        if (strcmp(canon[i], candidate) == 0) return 1;
        if (strncmp(canon[i], candidate, clen) == 0 && (candidate[clen - 1] == '/' || canon[i][clen] == '/'))
            return 1;
    }
    return 0;
}

#define LL_READ_FILE (1ULL << 2)
#define MAX_READ_WALK_DEPTH 64

static int is_denied_exact(const char *candidate, char canon[][PATH_MAX], size_t deny_count)
{
    for (size_t i = 0; i < deny_count; i++)
        if (strcmp(canon[i], candidate) == 0) return 1;
    return 0;
}

// Landlock only has allow rules, so "read everything except these paths" is built as a
// complement: a subtree that holds no denied path is granted whole, a directory that holds
// one is opened and its children are granted one by one, and the denied path itself gets
// nothing. Symbolic links are skipped because Landlock checks the real target.
// An entry that appears later next to a denied path stays unreadable, which fails closed.
// Only READ_FILE is handled: a grant on a listed parent would also cover the denied folder,
// so file names inside it can be listed while their contents cannot be read.
static int grant_reads_except(int rules, const char *dir, char canon[][PATH_MAX],
                              size_t deny_count, int depth)
{
    if (depth > MAX_READ_WALK_DEPTH) return 0;
    int fd = open(dir, O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW);
    // A directory this user cannot list hides no more than the OS already hides.
    if (fd < 0) return errno == EACCES || errno == EPERM || errno == ENOENT || errno == ENOTDIR;
    DIR *stream = fdopendir(fd);
    if (stream == NULL) {
        close(fd);
        return 0;
    }
    int ok = 1;
    struct dirent *entry;
    while (ok && (entry = readdir(stream)) != NULL) {
        if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) continue;
        char child[PATH_MAX];
        int n = snprintf(child, sizeof(child), "%s/%s", strcmp(dir, "/") == 0 ? "" : dir, entry->d_name);
        if (n <= 0 || (size_t)n >= sizeof(child)) continue;
        if (is_denied_exact(child, canon, deny_count)) continue;
        struct stat st;
        if (lstat(child, &st) != 0 || S_ISLNK(st.st_mode)) continue;
        if (S_ISDIR(st.st_mode)) {
            if (path_contains_any_deny(child, canon, deny_count))
                ok = grant_reads_except(rules, child, canon, deny_count, depth + 1);
            else
                (void)add_landlock_rule(rules, child, NULL, LL_READ_FILE, 1);
        } else {
            (void)add_landlock_rule(rules, child, NULL, LL_READ_FILE, 0);
        }
    }
    closedir(stream);
    return ok;
}

static int restrict_sandbox(
    const char *project,
    const char *identity,
    const char *tmp,
    const char *const *deny_reads,
    size_t deny_count)
{
    if (deny_count > MAX_DENY_READS) return 0;
    int has_project = project != NULL && *project != '\0';
    // Full access and a per-command relaxation are outside the read-deny promise (workbench R-76).
    // An allow-only ruleset there would break ordinary work: files created next to a denied path
    // would be unreadable and moves between directories would fail. Seatbelt can subtract paths,
    // so macOS still hides them as an extra layer.
    if (!has_project) return 1;

    long abi = syscall(__NR_landlock_create_ruleset, NULL, 0, 1 /* VERSION */);
    if (abi < 3) return 0;

    const uint64_t file_writes = (1ULL << 1) /* WRITE_FILE */ | (1ULL << 14) /* TRUNCATE */ |
                                 (abi >= 5 ? (1ULL << 15) /* IOCTL_DEV */ : 0);
    const uint64_t writes = file_writes | ((1ULL << 14) - (1ULL << 4));
    uint64_t handled = writes | (deny_count > 0 ? LL_READ_FILE : 0);
    int rules = (int)syscall(__NR_landlock_create_ruleset, &handled, sizeof(handled), 0);
    if (rules < 0) return 0;

    static char canon[MAX_DENY_READS][PATH_MAX];
    for (size_t i = 0; i < deny_count; i++) {
        if (!canonicalize_deny_path(deny_reads[i], canon[i])) {
            close(rules);
            return 0;
        }
    }

    // A project or temporary folder that holds a denied path gets writes here and its
    // readable part from the walk below.
    int ok = add_landlock_rule(rules, project, identity, writes, 1);
    if (strcmp(project, tmp) != 0)
        ok = ok && add_landlock_rule(rules, tmp, NULL, writes, 1);
    ok = ok && add_landlock_rule(rules, "/dev/null", NULL, file_writes, 0);
    if (deny_count > 0)
        ok = ok && grant_reads_except(rules, "/", canon, deny_count, 0);

    ok = ok && prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) == 0 &&
         syscall(__NR_landlock_restrict_self, rules, 0) == 0;
    close(rules);
    return ok;
}
#endif

// Probe both sides of the write policy with harmless device opens. No test bytes are
// written. A missing backend, failed installation or ineffective profile all fail.
static int probe_sandbox(void)
{
    char tmp[PATH_MAX];
    if (!temporary_directory(tmp)) return 1;
    int fd = open("/dev/zero", O_WRONLY);
    if (fd < 0) return 1;
    close(fd);
    if (!restrict_sandbox(tmp, NULL, tmp, NULL, 0)) return 1;
    fd = open("/dev/zero", O_WRONLY);
    if (fd >= 0 || (errno != EPERM && errno != EACCES)) return 1;
    fd = open("/dev/null", O_WRONLY);
    if (fd < 0) return 1;
    close(fd);
    return puts(tmp) < 0;
}

// M18 D-115 (#428): Probe that the OS sandbox genuinely enforces read denial on a target file
// while still enforcing write restriction. Required before enabling headless vault or CLI admin.
static int probe_read_deny(const char *probe_file)
{
    char tmp[PATH_MAX];
    if (!probe_file || probe_file[0] != '/' || !temporary_directory(tmp)) return 1;
    int fd = open(probe_file, O_RDONLY);
    if (fd < 0) return 1;
    close(fd);
    const char *denies[1] = { probe_file };
    if (!restrict_sandbox(tmp, NULL, tmp, denies, 1)) return 1;
    fd = open(probe_file, O_RDONLY);
    if (fd >= 0 || (errno != EPERM && errno != EACCES)) {
        if (fd >= 0) close(fd);
        return 1;
    }
    fd = open("/dev/zero", O_WRONLY);
    if (fd >= 0 || (errno != EPERM && errno != EACCES)) {
        if (fd >= 0) close(fd);
        return 1;
    }
    return puts("read-deny-ok") < 0;
}

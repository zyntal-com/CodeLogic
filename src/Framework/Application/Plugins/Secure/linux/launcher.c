#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/landlock.h>
#include <linux/seccomp.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <unistd.h>

#include <signal.h>
#include <string.h>
#include <poll.h>
#include <sched.h>
#include <sys/wait.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/ioctl.h>
#include <asm/sockios.h>

// Applies every restriction, then becomes the .NET worker. Runs before the runtime starts any thread.
// Preview: this profile still needs an independent review.

#if defined(__x86_64__)
#define WORKER_ARCH AUDIT_ARCH_X86_64
#define DYNAMIC_LINKER "/lib64/ld-linux-x86-64.so.2"
#elif defined(__aarch64__)
#define WORKER_ARCH AUDIT_ARCH_AARCH64
#define DYNAMIC_LINKER "/lib/ld-linux-aarch64.so.1"
#else
#error "Only x86-64 and ARM64 are supported"
#endif

// The newest layout of struct landlock_ruleset_attr. Older system headers miss the last members.
struct ruleset {
    __u64 files, network, scoped;
};
#ifndef SYS_fchmodat2
#define SYS_fchmodat2 452
#endif
#define LANDLOCK_IOCTL_DEVICE (1ULL << 15) // version 5
#define LANDLOCK_TCP 3ULL                  // version 4: bind and connect
#define LANDLOCK_SCOPE 3ULL                // version 6: abstract sockets and signals

static int checked(int result, const char *what) {
    if (result < 0) {
        perror(what);
        exit(1);
    }
    return result;
}

static void allow(int rules, const char *path, int directory, int executable) {
    struct landlock_path_beneath_attr grant = {
        .parent_fd = checked(open(path, O_PATH | O_CLOEXEC), path),
        .allowed_access = LANDLOCK_ACCESS_FS_READ_FILE |
            (directory ? LANDLOCK_ACCESS_FS_READ_DIR : 0) |
            (executable ? LANDLOCK_ACCESS_FS_EXECUTE : 0)
    };
    checked(syscall(SYS_landlock_add_rule, rules, LANDLOCK_RULE_PATH_BENEATH, &grant, 0), path);
    close(grant.parent_fd);
}

#define REFUSE BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | EPERM)
#define LOAD_NUMBER BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr))
#define LOAD_ARG(n) BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args[n]))
#define DENY(n) BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_##n, 0, 1), REFUSE
// The first argument is a process ID: allow only the caller itself, given as 0 or by its own ID.
#define OWN_PROCESS_ONLY(n) \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_##n, 0, 5), \
    LOAD_ARG(0), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 0, 2, 0), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, self, 1, 0), \
    REFUSE, \
    LOAD_NUMBER

static void verify_budget(const char *name, const char *expected) {
    char line[128];
    FILE *f = fopen(name, "r");
    if (!f || !fgets(line, sizeof(line), f) || strcmp(line, expected)) {
        fprintf(stderr, "Missing or unexpected cgroup limit: %s\n", name);
        exit(1);
    }
    fclose(f);
}

static void verify_scope(void) {
    int cwd = checked(open(".", O_PATH | O_DIRECTORY | O_CLOEXEC), "cwd");
    char path[4096];
    FILE *f = fopen("/proc/self/cgroup", "r");
    if (!f || fscanf(f, "0::/%4095[^\n]", path) != 1 || strstr(path, "..")) {
        fprintf(stderr, "Control groups version 2 are required\n");
        exit(1);
    }
    fclose(f);
    checked(chdir("/sys/fs/cgroup"), "unified hierarchy");
    checked(chdir(path), "scope");
    verify_budget("memory.max", "268435456\n");
    verify_budget("cpu.max", "50000 100000\n");
    verify_budget("pids.max", "64\n");
    checked(fchdir(cwd), "restore cwd");
    close(cwd);
}

static void confine(char **argv) {
    checked(prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0), "no_new_privs");
    int abi = checked(syscall(SYS_landlock_create_ruleset, NULL, 0,
                              LANDLOCK_CREATE_RULESET_VERSION), "Landlock ABI");
    if (abi < 3) {
        fprintf(stderr, "Landlock version 3 or later is required (Linux 6.2)\n");
        exit(1);
    }
    struct ruleset policy = {
        .files = ((LANDLOCK_ACCESS_FS_TRUNCATE << 1) - 1) | (abi >= 5 ? LANDLOCK_IOCTL_DEVICE : 0),
        .network = abi >= 4 ? LANDLOCK_TCP : 0,
        .scoped = abi >= 6 ? LANDLOCK_SCOPE : 0
    };
    size_t size = abi >= 6 ? 24 : abi >= 4 ? 16 : 8;
    int rules = checked(syscall(SYS_landlock_create_ruleset, &policy, size, 0), "ruleset");
    allow(rules, argv[1], 0, 1); // dotnet
    allow(rules, argv[2], 1, 0); // host/fxr
    allow(rules, argv[3], 1, 0); // shared framework
    allow(rules, ".", 1, 0);     // isolated build output
    allow(rules, argv[5], 1, 0);
    allow(rules, "/usr/lib", 1, 0);
    allow(rules, DYNAMIC_LINKER, 0, 1);
    allow(rules, "/etc/ld.so.cache", 0, 0);
    allow(rules, "/dev/urandom", 0, 0);
    allow(rules, "/proc/meminfo", 0, 0);
    allow(rules, "/proc/self/maps", 0, 0);
    allow(rules, "/proc/self/status", 0, 0);
    allow(rules, "/proc/cpuinfo", 0, 0);
    checked(syscall(SYS_landlock_restrict_self, rules, 0), "restrict");
    close(rules);

    unsigned self = (unsigned)getpid();
    struct sock_filter filter[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, WORKER_ARCH, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        LOAD_NUMBER,
        BPF_JUMP(BPF_JMP | BPF_JGE | BPF_K, 0x40000000, 0, 1), // x32 calls
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        // Let libc fall back to clone so the kernel-visible flags can be checked.
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_clone3, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | ENOSYS),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_clone, 0, 4),
        LOAD_ARG(0),
        BPF_JUMP(BPF_JMP | BPF_JSET | BPF_K, CLONE_THREAD, 1, 0),
        REFUSE,
        LOAD_NUMBER,

        // New processes and other processes.
        DENY(execveat), DENY(ptrace), DENY(process_vm_readv), DENY(process_vm_writev), DENY(process_madvise),
        DENY(pidfd_open), DENY(pidfd_getfd), DENY(pidfd_send_signal), DENY(kcmp), DENY(move_pages), DENY(migrate_pages),
        DENY(kill), DENY(tkill), DENY(rt_sigqueueinfo), DENY(rt_tgsigqueueinfo),
        OWN_PROCESS_ONLY(tgkill),
        // These need no special right to weaken or stop another process of the same user.
        OWN_PROCESS_ONLY(prlimit64), OWN_PROCESS_ONLY(sched_setaffinity),
        DENY(setpriority), DENY(ioprio_set), DENY(sched_setscheduler), DENY(sched_setparam), DENY(sched_setattr),
        // The kernel sends a signal to the owner of a descriptor. Never let the worker choose owner or signal.
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_fcntl, 0, 6),
        LOAD_ARG(1),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, F_SETOWN, 2, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, F_SETSIG, 1, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, F_SETOWN_EX, 0, 1),
        REFUSE,
        LOAD_NUMBER,
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_ioctl, 0, 5),
        LOAD_ARG(1),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, FIOSETOWN, 1, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SIOCSPGRP, 0, 1),
        REFUSE,
        LOAD_NUMBER,
        // The worker must keep dying with its monitor.
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_prctl, 0, 4),
        LOAD_ARG(0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, PR_SET_PDEATHSIG, 0, 1),
        REFUSE,
        LOAD_NUMBER,

        // Network and shared objects.
        DENY(socket), DENY(socketpair), DENY(io_uring_setup),
        DENY(shmget), DENY(shmat), DENY(shmctl), DENY(msgget), DENY(msgsnd), DENY(msgrcv), DENY(msgctl),
        DENY(semget), DENY(semctl), DENY(semop), DENY(semtimedop), DENY(mq_open), DENY(mq_unlink),

        // File details that Landlock doesn't cover.
        DENY(fchmod), DENY(fchmodat), DENY(fchmodat2), DENY(fchown), DENY(fchownat), DENY(utimensat),
        DENY(setxattr), DENY(lsetxattr), DENY(fsetxattr), DENY(removexattr), DENY(lremovexattr), DENY(fremovexattr),
        DENY(inotify_add_watch),

        // Kernel features a plugin never needs.
        DENY(perf_event_open), DENY(bpf), DENY(add_key), DENY(keyctl), DENY(request_key), DENY(syslog),
        DENY(unshare), DENY(setns), DENY(mount), DENY(userfaultfd),
#ifdef __x86_64__
        // Older calls that ARM64 doesn't have.
        DENY(fork), DENY(vfork), DENY(chmod), DENY(chown), DENY(lchown), DENY(utime), DENY(utimes), DENY(futimesat),
#endif
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_fprog prog = { .len = sizeof(filter)/sizeof(filter[0]), .filter = filter };
    checked(prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &prog), "seccomp");
    checked(dprintf(2, "CL-READY\n"), "ready");
    checked(execl(argv[1], argv[1], argv[4], argv[5], NULL), "exec");
}


int main(int argc, char **argv) {
    if (argc != 7) return 1;
    if (geteuid() == 0) {
        fprintf(stderr, "Refusing to run a plugin as root\n");
        return 1;
    }
    verify_scope();
    for (int i = 0; i < 3; i++) {
        struct stat st;
        if (fstat(i, &st) || !S_ISFIFO(st.st_mode)) {
            fprintf(stderr, "Expected private pipes for all standard descriptors\n");
            return 1;
        }
    }
    checked(close_range(3, ~0U, 0), "close_range");
    checked(setrlimit(RLIMIT_CORE, &(struct rlimit){0, 0}), "core limit");
    int host = checked(syscall(SYS_pidfd_open, atoi(argv[6]), 0), "host pidfd");
    pid_t parent = getpid();
    pid_t child = checked(fork(), "fork");
    if (!child) {
        close(host);
        checked(prctl(PR_SET_PDEATHSIG, SIGKILL), "parent death");
        if (getppid() != parent) return 1;
        confine(argv);
        return 1;
    }

    // Keep host lifetime observation outside the worker. A worker cannot ignore SIGKILL.
    int pidfd = syscall(SYS_pidfd_open, child, 0);
    struct pollfd watch[] = { {host, POLLIN, 0}, {pidfd, POLLIN, 0}, {0, 0, 0} };
    if (pidfd < 0 || poll(watch, 3, -1) < 0 || watch[0].revents || watch[2].revents)
        kill(child, SIGKILL);
    int status;
    checked(waitpid(child, &status, 0), "reap worker");
    return WIFEXITED(status) ? WEXITSTATUS(status) : 1;
}

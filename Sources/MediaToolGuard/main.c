#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <spawn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/event.h>
#include <sys/file.h>
#include <sys/wait.h>
#include <unistd.h>

extern char **environ;

static void ignore_interrupt(int signal_number) { (void)signal_number; }

static int reap(pid_t child) {
    int status;
    pid_t waited;
    do { waited = waitpid(child, &status, 0); } while (waited == -1 && errno == EINTR);
    if (waited == -1) return EXIT_FAILURE;
    if (WIFEXITED(status)) return WEXITSTATUS(status);
    if (WIFSIGNALED(status)) return 128 + WTERMSIG(status);
    return EXIT_FAILURE;
}

static int stop(pid_t child, int reason) {
    kill(-child, SIGKILL);
    reap(child);
    return reason;
}

int main(int argc, char **argv) {
    sigset_t interrupts;
    sigemptyset(&interrupts);
    sigaddset(&interrupts, SIGTERM);
    sigaddset(&interrupts, SIGINT);
    sigaddset(&interrupts, SIGHUP);
    if (sigprocmask(SIG_BLOCK, &interrupts, NULL) == -1) return EXIT_FAILURE;

    if (argc < 3 || argv[2][0] != '/') return EXIT_FAILURE;
    char *end;
    long owner = strtol(argv[1], &end, 10);
    if (*end || owner <= 1 || owner != getppid()) return EXIT_FAILURE;

    const char *tool = strrchr(argv[2], '/') + 1;
    int system_utility = !strcmp(argv[2], "/usr/bin/curl") || !strcmp(argv[2], "/usr/bin/tar");
    if (!system_utility && strcmp(tool, "ffmpeg") && strcmp(tool, "ffprobe") && strcmp(tool, "llama-server") &&
        strcmp(tool, "sherpa-onnx-offline-speaker-diarization")) return EXIT_FAILURE;
    // A terminal can kill the entire foreground job. The watcher needs to outlive its owner.
    if (getpgrp() != getpid() && setpgid(0, 0) == -1) return EXIT_FAILURE;

    int watch = kqueue();
    if (watch == -1 || fcntl(watch, F_SETFD, FD_CLOEXEC) == -1) {
        perror("media guard: kqueue");
        return EXIT_FAILURE;
    }
    struct sigaction action = { .sa_handler = ignore_interrupt };
    sigemptyset(&action.sa_mask);
    if (sigaction(SIGTERM, &action, NULL) == -1 || sigaction(SIGINT, &action, NULL) == -1 ||
        sigaction(SIGHUP, &action, NULL) == -1) return EXIT_FAILURE;

    // Arm the owner watch before launching anything. It also handles a CLI or app killed with SIGKILL.
    struct kevent changes[4];
    EV_SET(&changes[0], owner, EVFILT_PROC, EV_ADD | EV_ONESHOT, NOTE_EXIT, 0, NULL);
    EV_SET(&changes[1], SIGTERM, EVFILT_SIGNAL, EV_ADD, 0, 0, NULL);
    EV_SET(&changes[2], SIGINT, EVFILT_SIGNAL, EV_ADD, 0, 0, NULL);
    EV_SET(&changes[3], SIGHUP, EVFILT_SIGNAL, EV_ADD, 0, 0, NULL);
    if (kevent(watch, changes, 4, NULL, 0, NULL) == -1) {
        perror("media guard: watch owner");
        return EXIT_FAILURE;
    }
    // Keep an installer lease until the transfer has exited, even if its parent is killed.
    const char *lease_path = getenv("FARI_STYLE_TRANSFER_LOCK");
    if (system_utility && lease_path != NULL) {
        int lease = open(lease_path, O_WRONLY | O_CLOEXEC | O_NOFOLLOW);
        if (lease == -1 || flock(lease, LOCK_EX | LOCK_NB) == -1) return EXIT_FAILURE;
    }
    unsetenv("FARI_STYLE_TRANSFER_LOCK");
    if (owner != getppid()) return EXIT_FAILURE;
    if (sigprocmask(SIG_UNBLOCK, &interrupts, NULL) == -1) return EXIT_FAILURE;

    posix_spawnattr_t attributes;
    int error = posix_spawnattr_init(&attributes);
    if (error) return EXIT_FAILURE;
    sigset_t defaults = interrupts, unblocked;
    sigaddset(&defaults, SIGPIPE);
    sigemptyset(&unblocked);
    error = posix_spawnattr_setsigdefault(&attributes, &defaults);
    if (!error) error = posix_spawnattr_setsigmask(&attributes, &unblocked);
    if (!error) error = posix_spawnattr_setpgroup(&attributes, 0);
    if (!error) error = posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK);

    pid_t child;
    if (!error) error = posix_spawn(&child, argv[2], NULL, &attributes, &argv[2], environ);
    posix_spawnattr_destroy(&attributes);
    if (error) {
        fprintf(stderr, "media guard: %s\n", strerror(error));
        return EXIT_FAILURE;
    }

    EV_SET(&changes[0], child, EVFILT_PROC, EV_ADD | EV_ONESHOT, NOTE_EXIT, 0, NULL);
    if (kevent(watch, changes, 1, NULL, 0, NULL) == -1) {
        if (errno == ESRCH) return reap(child);
        return stop(child, EXIT_FAILURE);
    }

    // Only the actual decoder keeps the stream ends open.
    close(STDIN_FILENO);
    close(STDOUT_FILENO);
    close(STDERR_FILENO);
    for (;;) {
        struct kevent event;
        int ready = kevent(watch, NULL, 0, &event, 1, NULL);
        if (ready == -1 && errno == EINTR) continue;
        if (ready != 1 || (event.flags & EV_ERROR)) return stop(child, EXIT_FAILURE);
        if (event.filter == EVFILT_PROC && event.ident == (uintptr_t)child) return reap(child);
        if (event.filter == EVFILT_SIGNAL) return stop(child, 128 + (int)event.ident);
        return stop(child, EXIT_FAILURE);
    }
}

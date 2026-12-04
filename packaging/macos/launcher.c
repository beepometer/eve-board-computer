#include <dlfcn.h>
#include <limits.h>
#include <mach-o/dyld.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

typedef int (*hostfxr_main_fn)(int, const char **, const char *, const char *, const char *);

int main(int argc, const char **argv)
{
    char executable[PATH_MAX];
    char host[PATH_MAX];
    uint32_t executable_size = sizeof executable;
    if (_NSGetExecutablePath(executable, &executable_size) != 0 || !realpath(executable, host)) {
        fputs("Could not locate the EVE Board Computer executable.\n", stderr);
        return 1;
    }

    char resources[PATH_MAX], assembly[PATH_MAX], hostfxr[PATH_MAX];
    int directory_length = (int)(strrchr(host, '/') - host);
    if (snprintf(resources, sizeof resources, "%.*s/../Resources", directory_length, host) >= PATH_MAX ||
        snprintf(assembly, sizeof assembly, "%s/eve-board-computer.dll", resources) >= PATH_MAX ||
        snprintf(hostfxr, sizeof hostfxr, "%s/libhostfxr.dylib", resources) >= PATH_MAX) {
        fputs("The EVE Board Computer bundle path is too long.\n", stderr);
        return 1;
    }

    void *library = dlopen(hostfxr, RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    hostfxr_main_fn run = (hostfxr_main_fn)dlsym(library, "hostfxr_main_startupinfo");
    if (!run) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }

    // Use the bundle's process for AppKit and Keychain and preserve all explicit CLI modes.
    const char *desktop[] = {argv[0], "--desktop", NULL};
    struct stat input;
    int redirected = fstat(STDIN_FILENO, &input) == 0 &&
        (S_ISFIFO(input.st_mode) || S_ISREG(input.st_mode) || S_ISSOCK(input.st_mode));
    if (argc == 1 && !redirected) return run(2, desktop, host, resources, assembly);
    return run(argc, argv, host, resources, assembly);
}

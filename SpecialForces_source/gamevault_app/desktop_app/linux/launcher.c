#define _GNU_SOURCE
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static void open_browser_fallback(const char *url) {
    char app_arg[1024];
    snprintf(app_arg, sizeof(app_arg), "--app=%s/companion", url);
    const char *browsers[] = {
        "google-chrome", "chromium", "chromium-browser", "brave-browser", "microsoft-edge", NULL
    };
    for (int i = 0; browsers[i]; i++) {
        char *argv[] = {(char *)browsers[i], app_arg, NULL};
        execvp(browsers[i], argv);
    }
    char full[1024];
    snprintf(full, sizeof(full), "%s/companion", url);
    char *xdg[] = {"xdg-open", full, NULL};
    execvp("xdg-open", xdg);
}

int main(int argc, char **argv) {
    char exe_path[PATH_MAX];
    ssize_t n = readlink("/proc/self/exe", exe_path, sizeof(exe_path) - 1);
    if (n <= 0) return 1;
    exe_path[n] = '\0';

    char *slash = strrchr(exe_path, '/');
    if (slash) *slash = '\0';

    char script_path[PATH_MAX + 64];
    snprintf(script_path, sizeof(script_path), "%s/desktop_companion.py", exe_path);

    if (access(script_path, R_OK) == 0) {
        char **py_args = (char **)calloc((size_t)(argc + 4), sizeof(char *));
        int idx = 0;
        py_args[idx++] = "python3";
        py_args[idx++] = script_path;
        if (argc <= 1) {
            py_args[idx++] = "--show-ui";
        } else {
            for (int i = 1; i < argc; i++) py_args[idx++] = argv[i];
        }
        py_args[idx] = NULL;
        execvp("python3", py_args);
    }

    open_browser_fallback("https://gamevault-tyler-tejas.vercel.app");
    return 1;
}

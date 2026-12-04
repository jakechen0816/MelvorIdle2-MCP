// libhostfxr.so wrapper for Melvor Idle 2 (Linux) - bootstraps the MCP bridge
// into the game's .NET runtime. Linux counterpart of ../hostfxr_wrapper.c.
//
// Why: the game is a Godot 4 export template. Godot hosts CoreCLR through
// hostfxr_initialize_for_dotnet_command_line + a load_assembly_and_get_
// function_pointer delegate, a hosting mode that ignores DOTNET_STARTUP_HOOKS.
//
// How: Godot dlopen()s exactly <data_dir>/libhostfxr.so and dlsym()s three
// hostfxr_* functions out of it. This wrapper is installed under that name and
// has the ORIGINAL library (renamed libhostfxr_clr.so, same directory) as a
// DT_NEEDED dependency. dlsym() on a handle searches the handle first and then
// its dependency tree, so every hostfxr_* export is served by the real library
// automatically - no per-function thunks are needed. Only
// hostfxr_get_runtime_delegate is overridden: when Godot asks for the
// load_assembly delegate, the wrapper lets the real hostfxr produce it, then
// reuses that very delegate to load Melvor2BridgeHook.dll and call
// StartupHook::Bootstrap, which starts the bridge HTTP server on
// 127.0.0.1:17817. Nothing else runs in this library.
//
// Install layout (see InstallBridge.sh):
//   <data_dir>/libhostfxr_clr.so        original hostfxr, renamed in place
//   <data_dir>/libhostfxr.so            this wrapper
//   <game_root>/Melvor2BridgeHook.dll   managed bridge
// A Steam "verify integrity" restores the original libhostfxr.so over the
// wrapper; the game keeps working and only the bridge disappears.
//
// glibc portability: Steam may run the game inside the "soldier" runtime
// container (glibc 2.28). The libdl entry points are therefore pinned to their
// GLIBC_2.2.5 symbol versions, which every glibc since 2.2.5 provides (newer
// glibc keeps them as compat symbols). build.sh checks the result.
//
// Build: see build.sh

#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#if defined(__x86_64__)
__asm__(".symver dlsym_compat, dlsym@GLIBC_2.2.5");
__asm__(".symver dladdr_compat, dladdr@GLIBC_2.2.5");
__asm__(".symver dlopen_compat, dlopen@GLIBC_2.2.5");
extern void *dlsym_compat(void *, const char *);
extern int dladdr_compat(const void *, Dl_info *);
extern void *dlopen_compat(const char *, int);
#define DLSYM dlsym_compat
#define DLADDR dladdr_compat
#define DLOPEN dlopen_compat
#else
#define DLSYM dlsym
#define DLADDR dladdr
#define DLOPEN dlopen
#endif

#define EXPORT __attribute__((visibility("default")))

typedef void *hostfxr_handle;
typedef int hostfxr_delegate_type;
typedef int (*getdeg_fn)(const hostfxr_handle, hostfxr_delegate_type, void **);
// char_t is plain `char` (UTF-8) on Linux.
typedef int (*load_asm_fn)(const char *, const char *, const char *, const char *, void *, void **);

// hostfxr_delegate_type from hostfxr.h
#define HDT_LOAD_ASSEMBLY_AND_GET_FUNCTION_POINTER 5
#define UNMANAGEDCALLERSONLY_METHOD ((const char *)-1)

static volatile int s_booted;
static getdeg_fn s_real_getdeg;

// Lets InstallBridge.sh / UninstallBridge.sh tell this wrapper apart from the
// genuine Microsoft libhostfxr.so (e.g. after Steam "verify integrity" or a
// game update restored the original): `grep -q MELVOR2_MCP_HOSTFXR_WRAPPER`.
__attribute__((used)) static const char kWrapperMarker[] = "MELVOR2_MCP_HOSTFXR_WRAPPER";

// Same directory rules as the bridge itself (Bridge.DataFolder in C#):
//   MELVOR2_DATA_DIR, else $XDG_DATA_HOME or ~/.local/share + /Games By Malcs/Melvor Idle 2
static int DataDir(char *out, size_t n)
{
    const char *env = getenv("MELVOR2_DATA_DIR");
    if (env && *env) return snprintf(out, n, "%s", env) < (int)n;
    const char *xdg = getenv("XDG_DATA_HOME");
    if (xdg && *xdg) return snprintf(out, n, "%s/Games By Malcs/Melvor Idle 2", xdg) < (int)n;
    const char *home = getenv("HOME");
    if (!home || !*home) return 0;
    return snprintf(out, n, "%s/.local/share/Games By Malcs/Melvor Idle 2", home) < (int)n;
}

static void WriteLog(const char *msg)
{
    char dir[1024], path[1200];
    if (!DataDir(dir, sizeof(dir))) return;
    snprintf(path, sizeof(path), "%s/logs/hostfxr_wrapper.log", dir);
    FILE *f = fopen(path, "a");
    if (!f) return;
    time_t t = time(NULL);
    struct tm tmv;
    char ts[32] = "";
    if (localtime_r(&t, &tmv)) strftime(ts, sizeof(ts), "%Y-%m-%d %H:%M:%S", &tmv);
    fprintf(f, "%s %s\n", ts, msg);
    fclose(f);
}

// Directory (with trailing '/') that contains this wrapper library.
static int SelfDir(char *out, size_t n)
{
    Dl_info info;
    if (!DLADDR((void *)&SelfDir, &info) || !info.dli_fname) return 0;
    const char *slash = strrchr(info.dli_fname, '/');
    if (!slash) return 0;
    size_t len = (size_t)(slash - info.dli_fname) + 1;
    if (len + 1 > n) return 0;
    memcpy(out, info.dli_fname, len);
    out[len] = 0;
    return 1;
}

// The real hostfxr is loaded as our DT_NEEDED dependency; resolve its
// hostfxr_get_runtime_delegate explicitly through its full path.
static void EnsureReal(void)
{
    if (s_real_getdeg) return;
    char dir[1024], real[1100];
    if (!SelfDir(dir, sizeof(dir))) {
        WriteLog("EnsureReal: cannot determine wrapper directory");
        return;
    }
    snprintf(real, sizeof(real), "%slibhostfxr_clr.so", dir);
    void *h = DLOPEN(real, RTLD_LAZY | RTLD_LOCAL);
    if (!h) {
        WriteLog("EnsureReal: dlopen(libhostfxr_clr.so) failed");
        return;
    }
    s_real_getdeg = (getdeg_fn)DLSYM(h, "hostfxr_get_runtime_delegate");
    if (!s_real_getdeg) WriteLog("EnsureReal: real hostfxr lacks hostfxr_get_runtime_delegate");
}

// Bootstrap the managed bridge hook through the delegate Godot just asked
// for. Runs once, on Godot's own init thread, before any game code loads -
// the hook only starts a listener thread, so it returns immediately.
static void PiggybackBridge(load_asm_fn load)
{
    char dir[1024], hook[1200];
    if (!SelfDir(dir, sizeof(dir))) return;
    // <game_root>/data_*/  ->  <game_root>/
    size_t len = strlen(dir);
    if (len > 1) {
        dir[len - 1] = 0;
        char *slash = strrchr(dir, '/');
        if (slash) slash[1] = 0;
        else dir[len - 1] = '/';
    }
    snprintf(hook, sizeof(hook), "%sMelvor2BridgeHook.dll", dir);

    void *boot = NULL;
    int rc = load(hook, "StartupHook, Melvor2BridgeHook", "Bootstrap",
                  UNMANAGEDCALLERSONLY_METHOD, NULL, &boot);
    char msg[1500];
    if (rc == 0 && boot) {
        ((void (*)(void))boot)();
        snprintf(msg, sizeof(msg), "bridge bootstrapped via delegate: %s", hook);
    } else {
        snprintf(msg, sizeof(msg), "PiggybackBridge failed rc=0x%x boot=%p hook=%s",
                 (unsigned)rc, boot, hook);
    }
    WriteLog(msg);
}

EXPORT int hostfxr_get_runtime_delegate(const hostfxr_handle cxt, hostfxr_delegate_type type,
                                        void **delegate)
{
    EnsureReal();
    if (!s_real_getdeg) return (int)0x80008083; // CoreHostLibMissingFailure
    int rc = s_real_getdeg(cxt, type, delegate);
    char dbg[160];
    snprintf(dbg, sizeof(dbg), "get_runtime_delegate type=%d rc=0x%x out=%p", type, (unsigned)rc,
             delegate ? *delegate : NULL);
    WriteLog(dbg);
    if (rc == 0 && delegate && *delegate && type == HDT_LOAD_ASSEMBLY_AND_GET_FUNCTION_POINTER &&
        __sync_bool_compare_and_swap(&s_booted, 0, 1)) {
        PiggybackBridge((load_asm_fn)*delegate);
    }
    return rc;
}

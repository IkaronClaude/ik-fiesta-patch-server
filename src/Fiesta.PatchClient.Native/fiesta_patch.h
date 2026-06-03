/*
 * fiesta_patch.h - C API for the Fiesta client patcher (fiesta_patch.dll /
 * libfiesta_patch.so), built from Fiesta.PatchClient via NativeAOT.
 *
 * Link against the produced shared library, or LoadLibrary/dlopen it and
 * resolve "fiesta_patch_update". All strings are UTF-8.
 */
#ifndef FIESTA_PATCH_H
#define FIESTA_PATCH_H

#ifdef __cplusplus
extern "C" {
#endif

/*
 * Progress callback. Strings point at UTF-8 buffers valid only for the
 * duration of the call (copy them if you need to keep them). `total` is 0 when
 * indeterminate. `user` is whatever you passed to fiesta_patch_update.
 *   phase: "check" | "master" | "patch" | "extract"
 */
typedef void (*fiesta_patch_progress)(const char *phase,
                                      long long current,
                                      long long total,
                                      const char *message,
                                      void *user);

/*
 * Bring `client_dir` up to date from `base_url` (which serves patch-index.json).
 *   mode: 0 = update (apply missing patches)
 *         1 = light repair (re-apply master + newer patches; fixes a half-applied patch)
 *         2 = full repair (re-download the whole client from /download, then catch up)
 *   cb:   may be NULL.
 * Returns:
 *    0  already up to date
 *    1  updated / repaired
 *    2  updated AND the calling exe was replaced (self-update) -- relaunch it,
 *       then on next start delete the "<exe>.old" left next to it
 *   -1  error (network, hash mismatch, bad index, ...)
 *   -2  invalid arguments (null/empty base_url or client_dir)
 */
int fiesta_patch_update(const char *base_url,
                        const char *client_dir,
                        int mode,
                        fiesta_patch_progress cb,
                        void *user);

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* FIESTA_PATCH_H */

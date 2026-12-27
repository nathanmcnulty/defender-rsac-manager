# Packaged Windows XML fixtures

These synthetic policy files came from two native Linux GTK handoffs using
product commit `b71eb2d644dd411e0a529da3407384c820147f29`. The
[Linux candidate archive](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52079748133)
has SHA-256 `2411c7685a8354910a286ad22a45a904ea3a3e7b19a2aa5b645990bdb7a84190`.

- **legacy-copy** contains the explicit PolicyGroups copy of a legacy fixture.
  The handoff manifest digest was
  `f1c2ec3b584b6e76b62f24b240eecf66407878d134af2b0dcef632bf8cbb5742`.
- **reviewed-exception** contains the separate working copy proposed from
  offline synthetic evidence. The handoff manifest digest was
  `540adf136fa2ea494014b727c23d87c9bd150891cbae3af2d5b5aeb2ce7e10a0`.

Only the XML payloads are included. Keep their bytes intact. The hosted
workflow checks their hashes before passing them to the native XML parser.
These files qualify Linux package exports on a Windows parser. The signed
Windows archive's native export walkthrough and enforcement remain separate.

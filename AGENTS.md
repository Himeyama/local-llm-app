# Clean builds

- Before rebuilding, delete the previous build's generated binaries, intermediate files, and publish output. When building an installer, also delete previous local installers and their staging and verification directories.
- For the GUI and installer, clean the generated outputs under `bin/`, `obj/`, `publish/`, and `Editor/dist/`. For test or native builds, also clean the relevant `bin/`, `obj/`, or `target/` outputs.
- Limit cleanup to generated build artifacts in the workspace. Preserve source files, downloaded dependencies, deployed runtimes, models, and user data.

# Native inference server deployment

When changing the native inference server, build the release binary and copy the updated `local-rocm.exe` to both locations:

- `runtime/native/local-rocm.exe` in this repository.
- `C:\Users\hikari\AppData\Local\Programs\LocalLlmGui\app\runtime\native\local-rocm.exe`.

The installed location is outside the workspace and may require sandbox escalation. Verify both copies match the release binary and tell the user to restart the server.

# Release builds

- After making a fix, increment the application version and create an installer using the clean build procedure above.

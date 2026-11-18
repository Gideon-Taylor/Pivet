# Patched libgit2 for Windows x64

`win-x64/git2-a2bde63.dll` replaces the libgit2 that ships in LibGit2Sharp.NativeBinaries 2.0.321 (the
version LibGit2Sharp 0.29.0 uses). `Pivet.csproj` copies it over the package's copy after every build
and publish.

## Why

The package's libgit2 (commit a2bde63, v1.7.1) uses Windows' Schannel for TLS. When an HTTPS git server
sends a TLS CertificateRequest (asks for an optional client certificate), Schannel returns
`SEC_I_INCOMPLETE_CREDENTIALS`, and libgit2's handshake loop treats that as fatal. Every fetch and push
to such a server fails with:

    LibGit2SharpException: could not initialize security context:

Git for Windows (curl) connects to the same servers fine. GitHub, GitLab and most hosts don't request
client certificates, so they're unaffected. A public server that reproduces it: `https://client.badssl.com/`.

## The fix

Two small patches to `src/libgit2/streams/schannel.c`, in this folder:

1. `0001-...patch`: on `SEC_I_INCOMPLETE_CREDENTIALS`, retry once with `ISC_REQ_USE_SUPPLIED_CREDS`,
   i.e. carry on without a client certificate, as curl's Schannel backend does. Servers that require a
   certificate still fail the handshake.
2. `0002-...patch`: report handshake failures with the SSPI status code, for example
   `could not initialize security context: 0x80090331`, instead of an empty or stale system message.

Nothing else changes: same libgit2 commit, same exports, same build options as the package.

## Rebuilding the DLL

Needs Git and Visual Studio 2022 (or Build Tools) with the C++ workload, which includes CMake.

    git clone https://github.com/libgit2/libgit2.git
    cd libgit2
    git checkout a2bde63741977ca0f4ef7db2f609df320be67a08
    git am <path to this folder>\0001-*.patch <path to this folder>\0002-*.patch
    cmake -S . -B build -A x64 -D USE_SSH=OFF -D USE_HTTPS=Schannel -D BUILD_TESTS=OFF -D BUILD_CLI=OFF -D LIBGIT2_FILENAME=git2-a2bde63
    cmake --build build --config Release

Copy `build\Release\git2-a2bde63.dll` here. These are the options LibGit2Sharp.NativeBinaries 2.0.321's
`build.libgit2.ps1` uses. The file name must stay `git2-a2bde63`, because LibGit2Sharp 0.29.0 has it
compiled in.

## When to drop it

Remove this folder and the `PatchedLibgit2` targets in `Pivet.csproj` once a LibGit2Sharp release ships a
libgit2 with the fix. If LibGit2Sharp is upgraded before then, the build warns that this DLL is no longer
used: rebuild it from that version's libgit2 commit, with that version's file name.

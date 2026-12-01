/* API smoke test for a verified regular fixture under trusted owner-only directories. */
#include <stdio.h>

#if defined(_WIN32)
#include <windows.h>
#include <wchar.h>

static int probe(const wchar_t *path)
{
    if (!((path[0] >= L'A' && path[0] <= L'Z') ||
          (path[0] >= L'a' && path[0] <= L'z')) ||
        path[1] != L':' || path[2] != L'\\' || wcschr(path + 3, L':')) {
        fputs("Expected an absolute drive path without a stream suffix\n", stderr);
        return 1;
    }
    wchar_t root[] = {path[0], L':', L'\\', L'\0'};
    if (GetDriveTypeW(root) != DRIVE_FIXED) {
        fputs("Expected a fixed local drive\n", stderr);
        return 1;
    }
    wchar_t extended_path[32768];
    if (swprintf(extended_path, ARRAYSIZE(extended_path), L"\\\\?\\%ls", path) < 0) {
        fputs("Fixture path is too long\n", stderr);
        return 1;
    }
    /* Path attributes can change before open. Validate the resulting handle too. */
    DWORD attributes = GetFileAttributesW(extended_path);
    if (attributes == INVALID_FILE_ATTRIBUTES) {
        fprintf(stderr, "GetFileAttributesW failed (%lu)\n", GetLastError());
        return 1;
    }
    if (attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DEVICE)) {
        fputs("Expected a regular fixture path before open\n", stderr);
        return 1;
    }
    HANDLE file = CreateFileW(extended_path, GENERIC_WRITE, 0, NULL, OPEN_EXISTING,
                              FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (file == INVALID_HANDLE_VALUE) {
        fprintf(stderr, "CreateFileW failed (%lu)\n", GetLastError());
        return 1;
    }

    BY_HANDLE_FILE_INFORMATION info;
    wchar_t filesystem[32];
    int result = 1;
    if (GetFileType(file) != FILE_TYPE_DISK ||
        !GetFileInformationByHandle(file, &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
        info.nNumberOfLinks != 1) {
        fputs("Expected a regular, single-link fixture file\n", stderr);
    } else if (!GetVolumeInformationByHandleW(file, NULL, 0, NULL, NULL, NULL,
                                              filesystem, ARRAYSIZE(filesystem)) ||
               wcscmp(filesystem, L"NTFS") != 0) {
        fputs("Expected NTFS on the opened fixture's volume\n", stderr);
    } else if (!FlushFileBuffers(file)) {
        fprintf(stderr, "FlushFileBuffers failed (%lu)\n", GetLastError());
    } else {
        puts("FlushFileBuffers returned success");
        result = 0;
    }
    CloseHandle(file);
    return result;
}

int wmain(int argc, wchar_t **argv)
#elif defined(__APPLE__)
#include <fcntl.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <unistd.h>

static int probe(const char *path)
{
    if (path[0] != '/') {
        fputs("Expected an absolute fixture path\n", stderr);
        return 1;
    }
    /* This rejects known special files before open, but the path can be rebound. */
    struct stat info;
    if (lstat(path, &info) == -1) {
        perror("lstat");
        return 1;
    }
    if (!S_ISREG(info.st_mode)) {
        fputs("Expected a regular fixture path before open\n", stderr);
        return 1;
    }
    int file = open(path, O_WRONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (file == -1) {
        perror("open");
        return 1;
    }

    struct statfs volume;
    int result = 1;
    if (fstat(file, &info) == -1 || !S_ISREG(info.st_mode) ||
        info.st_nlink != 1 || info.st_uid != geteuid() || (info.st_mode & 077)) {
        fputs("Expected an owner-only, regular, single-link fixture file\n", stderr);
    } else if (fstatfs(file, &volume) == -1 || !(volume.f_flags & MNT_LOCAL) ||
               strcmp(volume.f_fstypename, "apfs") != 0) {
        fputs("Expected local APFS on the opened fixture's volume\n", stderr);
    } else if (fcntl(file, F_FULLFSYNC, 0) == -1) {
        perror("F_FULLFSYNC");
    } else {
        puts("F_FULLFSYNC returned success");
        result = 0;
    }
    close(file);
    return result;
}

int main(int argc, char **argv)
#else
int main(void)
{
    fputs("This probe requires Windows or macOS\n", stderr);
    return 2;
}
#endif

#if defined(_WIN32) || defined(__APPLE__)
{
    if (argc != 2) {
        fputs("Usage: flush_probe <verified existing regular fixture file>\n", stderr);
        return 2;
    }
    return probe(argv[1]);
}
#endif

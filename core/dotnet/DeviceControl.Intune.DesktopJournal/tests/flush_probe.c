/* API smoke test for an existing disposable file in a private local directory. */
#include <stdio.h>

#if defined(_WIN32)
#include <windows.h>

static int probe(const wchar_t *path)
{
    HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, NULL, OPEN_EXISTING,
                              FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (file == INVALID_HANDLE_VALUE) {
        fprintf(stderr, "CreateFileW failed (%lu)\n", GetLastError());
        return 1;
    }

    BY_HANDLE_FILE_INFORMATION info;
    int result = 1;
    if (GetFileType(file) != FILE_TYPE_DISK ||
        !GetFileInformationByHandle(file, &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
        info.nNumberOfLinks != 1) {
        fputs("Expected a regular, single-link fixture file\n", stderr);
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
#include <sys/stat.h>
#include <unistd.h>

static int probe(const char *path)
{
    int file = open(path, O_WRONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (file == -1) {
        perror("open");
        return 1;
    }

    struct stat info;
    int result = 1;
    if (fstat(file, &info) == -1 || !S_ISREG(info.st_mode) ||
        info.st_nlink != 1 || info.st_uid != geteuid() || (info.st_mode & 077)) {
        fputs("Expected an owner-only, regular, single-link fixture file\n", stderr);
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
        fputs("Usage: flush_probe <existing disposable fixture file>\n", stderr);
        return 2;
    }
    return probe(argv[1]);
}
#endif

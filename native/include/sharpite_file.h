#ifndef SHARPITE_FILE_H
#define SHARPITE_FILE_H

#include <errno.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

SP int sp_open_regular_file(const char *path, int access, int create) {
  if (!path || access < 1 || access > 3 || create < 0 || create > 2)
    return -1;
  struct stat info;
  if (lstat(path, &info) == 0) {
    if (!S_ISREG(info.st_mode) || create == 2)
      return -1;
  } else if (create == 0 || errno != ENOENT) {
    return -1;
  }
  // Inspect the same descriptor that FileStream will use. Opening with
  // O_NONBLOCK prevents a FIFO from blocking before it can be rejected.
  int flags = access == 3 ? O_RDWR : (access == 2 ? O_WRONLY : O_RDONLY);
  if (create != 0)
    flags |= O_CREAT;
  if (create == 2)
    flags |= O_EXCL;
  int fd = open(path, flags | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC, 0600);
  if (fd < 0)
    return -1;
  if (fstat(fd, &info) == 0 && S_ISREG(info.st_mode) && (access == 1 || info.st_nlink == 1))
    return fd;
  close(fd);
  return -1;
}

#endif

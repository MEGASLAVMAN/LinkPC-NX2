/* LinkPC NX2 - a small FTP server for the SD card (passive mode). POSIX; also builds on a PC for tests. */
#pragma once

#define FTP_PORT 1337
#define FTP_USER "linkpc"
#define FTP_LINES 5

typedef struct {
    int on;
    int clients;
    int locked;                  /* too many wrong passwords; turning it off and on again unlocks */
    long long bytes;             /* file bytes moved since it was turned on */
    int received, deleted, renamed; /* what clients did, for the sounds; they only grow */
    char log[FTP_LINES][200];    /* last actions, oldest first */
} ftp_status;

/* root: the folder shown as "/", without the final '/'. Returns 0 if the port cannot be opened. */
int ftp_start(const char *root, const char *password, int port);
void ftp_stop(void);
void ftp_get(ftp_status *out);

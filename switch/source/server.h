/* LinkPC NX2 - receive files from a PC over the local network. */
#pragma once

enum { LK_WAITING, LK_RECEIVING, LK_VERIFYING, LK_RECONNECTING, LK_DONE, LK_ERROR, LK_PAUSED };

typedef struct {
    int phase;
    int stalled;                 /* nothing has arrived for a couple of seconds */
    int index, count;            /* file number of the game being sent */
    long long gdone, gtotal;     /* bytes of the whole game, before this file and in all */
    char name[768];              /* file being received, relative to the root */
    long long off, total;        /* bytes of that file */
    long long session;           /* bytes received since the app opened */
    int bad_blocks;              /* blocks that failed the hash check and were asked again */
    int bad_pin;                 /* wrong codes so far; 5 locks the server */
    char message[256];           /* why something was refused or failed */
    int finished;                /* queues that ended; the app plays its sound when it grows */
    int arrived;                 /* files received and renamed into place, for the small tick */
    int finished_bad;            /* the last one ended with a game missing */
} lk_status;

typedef struct {
    const char *root;            /* destination folder, ends with '/' */
    const char *pin;             /* 4 digits */
    /* called several times a second while busy; return nonzero to abort */
    int (*tick)(const lk_status *st, void *ctx);
    void *ctx;
    const char *list;            /* GameNativePC's games.txt, or NULL */
} lk_config;

#define LK_PORT 8766
#define LK_VERSION "0.3.0"
#define LK_PROTO 2
#define LK_BLOCK (4 << 20)

int lk_listen(int port);
/* prepares an accepted socket */
void lk_accept(int fd);
/* reads and answers one request; returns 1 to keep the connection for the next one */
int lk_handle(int fd, const lk_config *cfg, lk_status *st);
/* UDP socket that lets DropLink find the Switch on the network (no code, no file access) */
int lk_discovery_open(int port);
void lk_discovery_answer(int fd);
#define LK_HELLO "DROPLINK?"

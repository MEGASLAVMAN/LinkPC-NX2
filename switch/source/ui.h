/* LinkPC NX2 - the screen, drawn in software; also builds on a PC to preview it. */
#pragma once
#include <stdint.h>
#include "ftp.h"
#include "server.h"

#define UI_W 1920
#define UI_H 1080

typedef struct {
    lk_status st;
    const char *address;   /* "" while there is no network */
    const char *pin;
    double speed;          /* MB/s */
    double t;              /* seconds since start, drives the animations */
    int tab;               /* 0 transfer, 1 FTP */
    ftp_status ftp;
    double ftp_speed;      /* MB/s */
    int ftp_failed;        /* the port could not be opened */
} ui_model;

/* px: UI_W * UI_H pixels, bytes R,G,B,A */
void ui_draw(uint32_t *px, const ui_model *m);

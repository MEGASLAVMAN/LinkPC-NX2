/* PC test harness: the same server.c, one request at a time. */
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/socket.h>
#include <unistd.h>
#include "../switch/source/server.h"
int main(int argc, char **argv)
{
    static lk_status st;
    lk_config cfg = { argv[1], "1234", 0, 0, argc > 3 ? argv[3] : NULL };
    int port = argc > 2 ? atoi(argv[2]) : LK_PORT;
    int s = lk_listen(port), u = lk_discovery_open(port);
    if (argc < 2 || s < 0) return 1;
    int client = -1;
    for (;;)
    {
        struct pollfd p[3] = { { s, POLLIN, 0 }, { u, POLLIN, 0 }, { client, POLLIN, 0 } };
        if (poll(p, 3, -1) <= 0) continue;
        if (p[1].revents & POLLIN) lk_discovery_answer(u);
        if (p[0].revents & POLLIN) { int c = accept(s, 0, 0); if (c >= 0) { if (client >= 0) close(client); client = c; lk_accept(c); } continue; }
        if (client >= 0 && p[2].revents && !lk_handle(client, &cfg, &st)) { close(client); client = -1; }
    }
}

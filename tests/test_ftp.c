/* PC test harness: the same ftp.c. */
#include <signal.h>
#include <stdlib.h>
#include <unistd.h>
#include "../switch/source/ftp.h"
int main(int argc, char **argv)
{
    signal(SIGPIPE, SIG_IGN);
    if (argc < 3 || !ftp_start(argv[1], "4827", atoi(argv[2]))) return 1;
    for (;;) pause();
}

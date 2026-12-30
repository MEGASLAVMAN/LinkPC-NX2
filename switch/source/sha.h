/* SHA-256 of one buffer, as 64 hex digits: the console's hardware on the Switch, plain C elsewhere. */
#pragma once
#include <stddef.h>
void sha256_hex(const void *data, size_t len, char out[65]);

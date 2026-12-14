#!/usr/bin/env python3
"""TLS handshake probe for the macOS tests.

Usage: mac-tls-probe.py SNI IP [INTERFACE]

Connects to IP:443, sends a ClientHello with SNI and prints one word first: ok, reset, timeout or error.
With INTERFACE the socket is bound to it (IP_BOUND_IF), which skips the routing table the same way
sing-box's own outbound connections do: the control case for "the bypass, not luck, does the work".
The certificate is not checked: only whether the handshake gets through matters here.
"""
import socket
import ssl
import sys

IP_BOUND_IF = 25  # <netinet/in.h> on macOS


def main() -> None:
    sni, ip = sys.argv[1], sys.argv[2]
    ifname = sys.argv[3] if len(sys.argv) > 3 else None
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.settimeout(8)
    if ifname:
        s.setsockopt(socket.IPPROTO_IP, IP_BOUND_IF, socket.if_nametoindex(ifname))
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    try:
        s.connect((ip, 443))
        with ctx.wrap_socket(s, server_hostname=sni) as t:
            print("ok " + str(t.version()))
    except ConnectionResetError:
        print("reset")
    except ssl.SSLEOFError:
        print("reset (EOF during handshake)")
    except socket.timeout:
        print("timeout")
    except (ssl.SSLError, OSError) as e:
        print("error " + type(e).__name__ + ": " + str(e))


main()

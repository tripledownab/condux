#!/usr/bin/env python3
# Refuses a rendered compose configuration whose edge publishes a TLS port under another number. Both
# deploys run it on their render before any container changes, and CI runs it on the production and
# staging renders.
#
# Caddy advertises HTTP/3 in an Alt-Svc header naming the port it listens on INSIDE the container. A
# browser follows that header to UDP on the same address, so an edge published as 9443 -> 443 sends its
# visitors to whatever holds UDP 443 there, and keeps sending them for the header's max age. On a shared
# host that is another stack's edge, answering for the same name. So each port the edge serves TLS on
# must be published under its own number, over TCP and UDP both, on the same address. Port 80 is plain
# HTTP, which advertises nothing, so it may be published as anything.
#
# Where the edge is told its ports through the environment (staging's EDGE_HTTPS_PORT and
# EDGE_INGEST_PORT), each must also be one of the ports published, or the site listens on a port
# nothing reaches.
#
#   docker compose ... config --format json > render.json
#   python3 check-edge-ports.py render.json
import json
import sys

PLAIN_HTTP = 80
LISTEN_PORT_VARIABLES = ("EDGE_HTTPS_PORT", "EDGE_INGEST_PORT")


def main(render_path):
    caddy = json.load(open(render_path))["services"]["caddy"]
    tls = [port for port in caddy.get("ports", []) if port["target"] != PLAIN_HTTP]

    moved = sorted({f"{port.get('published')}->{port['target']}" for port in tls if str(port.get("published")) != str(port["target"])})
    if moved:
        raise SystemExit("refusing to deploy, the edge publishes a TLS port under another number: " + ", ".join(moved))

    by_binding = {}
    for port in tls:
        by_binding.setdefault((port.get("host_ip", ""), port["target"]), set()).add(port.get("protocol", "tcp"))
    half = sorted(f"{address or '*'}:{target}" for (address, target), protocols in by_binding.items() if protocols != {"tcp", "udp"})
    if half:
        raise SystemExit("refusing to deploy, the edge publishes a TLS port without both TCP and UDP on one address: " + ", ".join(half))

    published = {target for _, target in by_binding}
    environment = caddy.get("environment") or {}
    unpublished = sorted(f"{name}={environment[name]}" for name in LISTEN_PORT_VARIABLES if name in environment and str(environment[name]) not in {str(target) for target in published})
    if unpublished:
        raise SystemExit("refusing to deploy, the edge listens on a port it does not publish: " + ", ".join(unpublished))

    print("edge port check: TLS on " + ", ".join(str(target) for target in sorted(published)) + ", each published under its own number over TCP and UDP")


if __name__ == "__main__":
    main(sys.argv[1])

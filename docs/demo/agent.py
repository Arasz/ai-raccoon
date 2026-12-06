#!/usr/bin/env python3
"""Calls one memory tool the way an agent does, over the racmem stdio proxy. Used by demo.tape.

Usage: agent.py remember "<text>" | agent.py ask "<question>"  (needs DEMO, DEMO_PORT, DEMO_PROJECT)
"""

import json
import os
import subprocess
import sys


def call(tool, arguments):
    proxy = subprocess.Popen(
        ["racmem", "--data-root", os.environ["DEMO"], "--port", os.environ["DEMO_PORT"]],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    messages = [
        {"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {},
                                                     "clientInfo": {"name": "demo", "version": "1"}}},
        {"method": "notifications/initialized"},
        {"id": 2, "method": "tools/call", "params": {"name": tool, "arguments": arguments}},
    ]
    for message in messages:
        proxy.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
        proxy.stdin.flush()
        if "id" in message:
            reply = json.loads(proxy.stdout.readline())
    proxy.stdin.close()
    proxy.wait(30)
    result = reply["result"]
    if result.get("isError"):
        sys.exit(result["content"][0]["text"])
    return json.loads(result["content"][0]["text"])


def main(verb, text):
    project = os.environ["DEMO_PROJECT"]
    if verb == "remember":
        call("add_memory", {"projectId": project, "content": text, "sessionId": "demo"})
        print("remembered")
        return
    payload = call("query", {"projectId": project, "query": text, "limit": 2, "sessionId": "demo"})
    data = payload["data"]
    for hit in data["results"]:
        legs = " + ".join(leg["legName"] for leg in data["evidenceByHash"][hit["hash"]]["legs"])
        print("%d. %s   [found by %s search]" % (hit["ranking"], hit["snippet"], legs))


if __name__ == "__main__":
    main(*sys.argv[1:3])

#!/usr/bin/env python3
"""Console WebSocket client: subscribe to one resource and print every event on the same connection.
   python tests/ws_client.py --url ws://localhost:8081/ws --token <JWT> --resource 2235-R1
"""
import argparse, asyncio, json
import websockets


async def main(a):
    async with websockets.connect(f"{a.url}?access_token={a.token}") as ws:
        await ws.send(json.dumps({"resourceId": a.resource}))
        print("server:", await ws.recv())
        print("waiting for notifications (Ctrl+C to stop)...")
        async for message in ws:
            print(json.dumps(json.loads(message), indent=2))


p = argparse.ArgumentParser()
p.add_argument("--url", default="ws://localhost:8081/ws")
p.add_argument("--token", required=True)
p.add_argument("--resource", default="2235-R1")
try:
    asyncio.run(main(p.parse_args()))
except KeyboardInterrupt:
    pass

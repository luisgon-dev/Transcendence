import json
import os
import sys
import time
from pathlib import Path
from urllib.parse import urlencode
from urllib.request import urlopen


def check_collector(base_url, now):
    query = urlencode({"query": 'timestamp(up{job="prometheus"} == 1)'})
    with urlopen(f"{base_url.rstrip('/')}/api/v1/query?{query}", timeout=8) as response:
        result = json.load(response)
    samples = result["data"]["result"]
    if result["status"] != "success" or len(samples) != 1:
        raise ValueError("Expected one successful Prometheus self-scrape")
    age = now - float(samples[0]["value"][1])
    if not -5 <= age <= 90:
        raise ValueError("Stale Prometheus self-scrape")


def main():
    try:
        check_collector(os.environ["PROMETHEUS_URL"], time.time())
    except (OSError, ValueError, KeyError, IndexError) as error:
        sys.exit(f"Collector check failed ({type(error).__name__})")
    ping = Path(os.environ["CREDENTIALS_DIRECTORY"], "ping-url").read_text().strip()
    try:
        with urlopen(ping, timeout=8) as response:
            if response.read(3) != b"OK":
                sys.exit("Heartbeat was not accepted")
    except (OSError, ValueError):
        sys.exit("Heartbeat delivery failed")


if __name__ == "__main__":
    main()

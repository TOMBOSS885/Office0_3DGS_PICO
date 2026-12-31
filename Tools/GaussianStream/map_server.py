"""Stable command-line entrypoint for the GaussianStream map server."""
from app.map_server import main

if __name__ == "__main__":
    raise SystemExit(main())

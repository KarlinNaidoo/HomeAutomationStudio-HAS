import logging
import os

import uvicorn

logging.basicConfig(level=logging.INFO)
uvicorn.run("has_analytics.app:app", host="0.0.0.0", port=int(os.environ.get("PORT", "8090")))

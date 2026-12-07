import os

from .service import Configuration, create_app

app = create_app(Configuration.load(os.environ.get("TRANSTOOLS_CONFIG", "/etc/transtools-auth/config.json")))

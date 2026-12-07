import argparse
import json
import os

from .service import Configuration, Database


def main():
    parser = argparse.ArgumentParser(description="Manage transtools invitations over SSH")
    parser.add_argument("--config", default=os.environ.get("TRANSTOOLS_CONFIG", "/etc/transtools-auth/config.json"))
    commands = parser.add_subparsers(dest="command", required=True)
    invite = commands.add_parser("invite")
    invite.add_argument("--label", required=True)
    invite.add_argument("--hours", type=int, default=168)
    commands.add_parser("devices")
    for command in ("disable", "enable"):
        device = commands.add_parser(command)
        device.add_argument("device_id")
    args = parser.parse_args()
    db = Database(Configuration.load(args.config).database)
    if args.command == "invite":
        result = db.create_invite(args.label, args.hours)
    elif args.command == "devices":
        result = db.list_devices()
    else:
        result = {"updated": db.set_enabled(args.device_id, args.command == "enable")}
    print(json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()

"""Select production services from `docker compose config --format json`.

Profiled tools are opt-in developer operations, never production applications.
Only service names are written to stdout; resolved environment values stay private.
"""
import json
import sys


def select_services(document):
    services = document.get("services")
    if not isinstance(services, dict):
        raise ValueError("Compose services are unavailable")
    selected = [name for name, configuration in services.items()
                if name != "demo-data-seeder" and not configuration.get("profiles")]
    required = {"auth-service", "club-service", "activity-service", "admin-service", "api-gateway"}
    if not required.issubset(selected):
        raise ValueError("The production service set is missing a required API service")
    return selected


if __name__ == "__main__":
    try:
        result = select_services(json.load(sys.stdin))
    except (ValueError, TypeError, AttributeError) as error:
        print(str(error), file=sys.stderr)
        raise SystemExit(1)
    print("\n".join(result))

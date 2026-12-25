"""Safe Clash config loading without YAML 1.1's on/off/yes/no coercion."""
import re

import yaml


class ConfigLoader(yaml.SafeLoader):
    # Keep the change local: other users of PyYAML must retain their resolvers.
    yaml_implicit_resolvers = {
        first: [(tag, pattern) for tag, pattern in resolvers
                if tag != "tag:yaml.org,2002:bool"]
        for first, resolvers in yaml.SafeLoader.yaml_implicit_resolvers.items()
    }


ConfigLoader.add_implicit_resolver(
    "tag:yaml.org,2002:bool",
    re.compile(r"^(?:true|True|TRUE|false|False|FALSE)$"),
    list("tTfF"),
)

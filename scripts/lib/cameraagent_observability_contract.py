"""Check the four CameraAgent observability assets in a local checkout.

The YAML reader accepts the block mappings, sequences and scalar lists used by
these assets. The PromQL scan resolves literal series and label references.
Both operate on the repository files without starting a collector or evaluating
queries. C# declarations supply the application series and candidate tags
from each producer file, filtered by the corresponding metric view. The
external inventory covers the runtime, ASP.NET Core, Prometheus and cAdvisor.
"""

import argparse
from collections import deque
from graphlib import CycleError, TopologicalSorter
import json
import os
from pathlib import Path
import re
import stat
import sys


REPO_ROOT = Path(__file__).resolve().parents[2]
ASSETS = Path("deploy/observability/cameraagent")
RULES = "cameraagent.rules.yml"
RULE_TESTS = "cameraagent.rules.test.yml"
VIEWS = Path("src/HVO.SkyMonitor.Common/Observability/SkyMonitorMetricViews.cs")
SCRAPE_LABELS = frozenset({"instance", "job"})
LABEL = re.compile(r"[a-zA-Z_][a-zA-Z0-9_]*")
METRIC = re.compile(r"[a-zA-Z_:][a-zA-Z0-9_:]*")
FORBIDDEN_LABEL = re.compile(
    r"(?:^|_)(?:job_?ids?|artifact_?ids?|user_?ids?|correlation_?ids?|request_?ids?|"
    r"trace_?ids?|span_?ids?|(?:file_?|object_?|url_?)?paths?|object_?keys?|"
    r"sql(?:_?(?:text|statement|query))?|time_?stamps?(?:_?utc)?|"
    r"db_(?:statement|query_text)|enduser_id|url_full|http_(?:target|url)|"
    r"(?:url_?)?query_?strings?|url_?query|payloads?)$"
)

# Runtime names follow the exporter convention exercised by the CameraAgent
# metrics authorization tests. Host metrics belong to the optional cAdvisor job.
RUNTIME_SERIES = {
    "dotnet_process_cpu_time_seconds_total": {"cpu_mode"},
    "dotnet_process_memory_working_set_bytes": set(),
    "dotnet_gc_heap_total_allocated_bytes_total": set(),
    "dotnet_gc_last_collection_heap_size_bytes": {"gc_heap_generation"},
    "dotnet_gc_pause_time_seconds_total": set(),
    "dotnet_gc_collections_total": {"gc_heap_generation"},
    "dotnet_monitor_lock_contentions_total": set(),
    "dotnet_thread_pool_queue_length_total": set(),
    "dotnet_thread_pool_thread_count_total": set(),
    "dotnet_exceptions_total": set(),
}
CADVISOR_SERIES = frozenset({
    "container_cpu_cfs_periods_total",
    "container_cpu_cfs_throttled_periods_total",
    "container_cpu_cfs_throttled_seconds_total",
    "container_cpu_usage_seconds_total",
    "container_spec_cpu_quota",
    "container_spec_cpu_period",
    "container_spec_memory_limit_bytes",
    "container_memory_working_set_bytes",
    "container_oom_events_total",
    "container_pressure_cpu_waiting_seconds_total",
    "container_pressure_cpu_stalled_seconds_total",
    "container_pressure_io_waiting_seconds_total",
    "container_pressure_io_stalled_seconds_total",
    "container_pressure_memory_waiting_seconds_total",
    "container_pressure_memory_stalled_seconds_total",
    "container_fs_reads_bytes_total",
    "container_fs_writes_bytes_total",
    "container_network_receive_bytes_total",
    "container_network_transmit_bytes_total",
})


class ContractError(ValueError):
    """A repository input failed the observability contract."""


def require(condition, location, message):
    if not condition:
        raise ContractError(f"{location}: {message}")


def repository_path(root, relative, *, directory=False):
    require(not relative.is_absolute() and ".." not in relative.parts,
            relative, "path must stay inside the repository")
    path = root
    try:
        for index, part in enumerate(relative.parts, 1):
            path /= part
            mode = path.lstat().st_mode
            require(not stat.S_ISLNK(mode), relative, "symlinks are not allowed")
            is_directory = directory or index < len(relative.parts)
            require(stat.S_ISDIR(mode) if is_directory else stat.S_ISREG(mode),
                    relative, "expected a directory" if is_directory else "expected a regular file")
    except OSError as error:
        raise ContractError(f"{relative}: {error.strerror}") from error
    return path


def read_text(root, relative):
    path = repository_path(root, relative)
    try:
        return path.read_text(encoding="utf-8")
    except (OSError, UnicodeError) as error:
        raise ContractError(f"{relative}: cannot read UTF-8: {error}") from error


def unique_mapping(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "mapping", f"duplicate key {key!r}")
        result[key] = value
    return result


def invalid_json_constant(value):
    raise ValueError(f"invalid JSON constant {value!r}")


def read_dashboard(root):
    location = ASSETS / "dashboard.json"
    document = read_text(root, location)
    try:
        return json.loads(document, object_pairs_hook=unique_mapping,
                          parse_constant=invalid_json_constant)
    except (ValueError, RecursionError) as error:
        raise ContractError(f"{location}: {error}") from error


SINGLE_QUOTED = r"'(?:[^']|'')*'"
DOUBLE_QUOTED = r'"(?:[^"\\\r\n]|\\.)*"'
YAML_QUOTED = re.compile(rf"{SINGLE_QUOTED}|{DOUBLE_QUOTED}")
YAML_COMMENT = re.compile(r"(?<!\S)#")
YAML_FLOW_END = re.compile(r"[,\]]|(?<!\S)#")
YAML_KEY = re.compile(r"([a-zA-Z_][a-zA-Z0-9_.-]*):(?:[ \t]+|$)")
YAML_NUMBER = re.compile(r"-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?")


def yaml_scalar(value, location):
    if value.startswith("'"):
        require(re.fullmatch(SINGLE_QUOTED, value), location, "invalid single-quoted YAML scalar")
        return value[1:-1].replace("''", "'")
    if value.startswith('"'):
        require(re.fullmatch(DOUBLE_QUOTED, value), location, "invalid double-quoted YAML scalar")
        try:
            return json.loads(value)
        except ValueError as error:
            raise ContractError(f"{location}: invalid YAML string escape: {error}") from error
    require(value and not re.match(r"[!&*|>{}\[\]@%\x60?,]", value)
            and not re.search(r":(?:\s|$)", value), location, "invalid or unsupported YAML scalar")
    if value in {"true", "false", "null"} or YAML_NUMBER.fullmatch(value):
        return json.loads(value)
    return value


def yaml_value(value, location):
    # YAML quoting applies only at the start of a scalar.
    if not value.startswith("["):
        quoted = YAML_QUOTED.match(value)
        comment = YAML_COMMENT.search(value, quoted.end() if quoted else 0)
        if comment:
            value = value[:comment.start()].rstrip()
        return yaml_scalar(value, location)
    values = []
    start = 1
    while True:
        while value[start:start + 1].isspace():
            start += 1
        quoted = YAML_QUOTED.match(value, start)
        end = YAML_FLOW_END.search(value, quoted.end() if quoted else start)
        require(end and end[0] != "#", location, "unterminated YAML scalar list")
        item = value[start:end.start()].rstrip()
        if item or values or end[0] == ",":
            values.append(yaml_scalar(item, location))
        if end[0] == "]":
            require(re.fullmatch(r"(?:\s+#.*)?", value[end.end():]), location,
                    "unexpected text after YAML scalar list")
            return values
        start = end.end()


def read_yaml(root, filename):
    path = ASSETS / filename
    lines = deque()
    for number, raw in enumerate(read_text(root, path).splitlines(), 1):
        content = raw.rstrip()
        if content and not content.lstrip().startswith("#"):
            require(not content.startswith("\t", len(content) - len(content.lstrip(" "))),
                    f"{path}:{number}", "tabs are not allowed in YAML indentation")
            lines.append((number, len(content) - len(content.lstrip(" ")), content.lstrip(" ")))

    def block(indent):
        sequence = lines[0][2] == "-" or lines[0][2].startswith("- ")
        entries = []
        keys = set()
        while lines and lines[0][1] == indent:
            number, _, raw = lines.popleft()
            location = f"{path}:{number}"
            if sequence:
                require(raw == "-" or raw.startswith("- "), location, "expected a YAML sequence item")
                value = raw[1:].strip()
                if YAML_KEY.match(value):
                    lines.appendleft((number, indent + len(raw) - len(value), value))
                    entries.append(block(lines[0][1]))
                    continue
            else:
                key = YAML_KEY.match(raw)
                require(key, location, "expected a YAML mapping entry")
                name = key[1]
                require(name not in keys, location, f"duplicate YAML key {name!r}")
                keys.add(name)
                value = raw[key.end():]
            if value and not value.startswith("#"):
                item = yaml_value(value, location)
            else:
                require(lines and lines[0][1] > indent, location, "missing indented YAML value")
                item = block(lines[0][1])
            require(not lines or lines[0][1] <= indent, location, "unexpected YAML indentation")
            entries.append(item if sequence else (name, item))
        return entries if sequence else dict(entries)

    require(lines and lines[0][1] == 0, path, "expected a YAML document at column one")
    try:
        return block(0)
    except (ValueError, RecursionError) as error:
        if isinstance(error, ContractError):
            raise
        raise ContractError(f"{path}: invalid YAML: {error}") from error


def mapping(value, location):
    require(isinstance(value, dict), location, "expected a mapping")
    return value


def items(value, location, *, allow_empty=False):
    require(isinstance(value, list) and (value or allow_empty), location,
            "expected a list" if allow_empty else "expected a nonempty list")
    return value


def nonempty_text(value, location):
    require(isinstance(value, str) and value.strip(), location, "expected nonempty text")
    return value


def label_key(name, location):
    normalized = re.sub(r"(?<=[a-z0-9])(?=[A-Z])", "_", name)
    normalized = re.sub(r"[^a-z0-9]+", "_", normalized.lower()).strip("_")
    require(not FORBIDDEN_LABEL.search(normalized), location,
            f"forbidden high-cardinality label {name!r}")
    return name


def label_mapping(value, location):
    labels = mapping(value, location)
    for name, text in labels.items():
        label_key(name, location)
        require(LABEL.fullmatch(name) and isinstance(text, str), location,
                f"expected a Prometheus label and string value for {name!r}")
    return labels


CS_IGNORED = re.compile(
    r'(?:"{3,})(?s:.*?)"{3,}|@"(?:[^"]|"")*"|//[^\n]*|/\*[\s\S]*?\*/'
    rf"|{DOUBLE_QUOTED}|'(?:[^'\\\n]|\\.)'"
)
CS_CALL = re.compile(
    rf"{DOUBLE_QUOTED}|\.\s*Create(ObservableUpDownCounter|ObservableCounter|ObservableGauge|"
    r"UpDownCounter|Counter|Histogram|Gauge)(?:\s*<[\w.]+>)?\s*\("
)
CS_TAG = re.compile(
    r"(?:\bnew\s*(?:KeyValuePair\s*<\s*string\s*,\s*object\??\s*>)?\("
    r"|\{|\b\w*[Tt]ags\.Add\()\s*(" + DOUBLE_QUOTED + r")\s*,|" + DOUBLE_QUOTED
)
CS_TERM = rf"(?:{DOUBLE_QUOTED}|[a-zA-Z_][a-zA-Z0-9_.]*)"
CS_METER = re.compile(
    rf"{DOUBLE_QUOTED}|\b(?:Meter\s+\w+\s*=\s*new(?:\s+Meter)?|new\s+Meter)"
    rf"\s*\(\s*({CS_TERM})\s*[,)]"
)
CS_CONSTANT = re.compile(rf'\bconst\s+string\s+(\w+)\s*=\s*({DOUBLE_QUOTED})\s*;')
CS_ARGUMENT = re.compile(rf"{DOUBLE_QUOTED}|<[\w,. ?]+>(?=\s*\()|[][{{}}(),]")
UNITS = {"s": "seconds", "ms": "milliseconds", "By": "bytes", "1": "", "Cel": "celsius"}
VIEW_ARM = re.compile(
    rf"(?m)^ *(Camera\s*\+\s*{DOUBLE_QUOTED}|{DOUBLE_QUOTED}(?:\s+or\s+{DOUBLE_QUOTED})*|_)"
    r"(?:\s+when\s+([\s\S]*?))?\s*=>\s*\[([^\]]*)\]"
)
VIEW_GUARD = re.compile(
    rf"name\s*==\s*{DOUBLE_QUOTED}"
    rf"|name\s+is\s+{DOUBLE_QUOTED}(?:\s+or\s+{DOUBLE_QUOTED})*"
    rf"|name\.StartsWith\(\s*{DOUBLE_QUOTED}\s*,\s*StringComparison\.Ordinal\s*\)"
)


def source_code(text):
    # Keep offsets and normal string literals for the declaration and tag scans.
    return CS_IGNORED.sub(lambda match: match[0] if re.fullmatch(DOUBLE_QUOTED, match[0])
                          else re.sub(r"[^\n]", " ", match[0]), text)


def string_literal(token, location):
    try:
        return json.loads(token)
    except ValueError as error:
        raise ContractError(f"{location}: unsupported string escape: {error}") from error


def constant_string(expression, constants, location):
    require(re.fullmatch(rf"{CS_TERM}(?:\s*\+\s*{CS_TERM})*", expression),
            location, "expected a literal or local string constant")
    parts = []
    for term in re.findall(CS_TERM, expression):
        if term.startswith('"'):
            parts.append(string_literal(term, location))
        else:
            require(term in constants, location, f"unknown string constant {term!r}")
            parts.append(constants[term])
    return "".join(parts)


def source_arguments(code, start, location):
    """Split a Meter call at top-level commas, keeping observable callbacks intact."""
    arguments = []
    stack = []
    for match in CS_ARGUMENT.finditer(code, start):
        token = match[0]
        if token in ("(", "[", "{"):
            stack.append({"(": ")", "[": "]", "{": "}"}[token])
        elif stack and token == stack[-1]:
            stack.pop()
        elif not stack and token in (",", ")"):
            arguments.append(code[start:match.start()].strip())
            if token == ")":
                return arguments
            start = match.end()
    raise ContractError(f"{location}: unterminated Meter call")


def series_names(name, unit, kind):
    name = re.sub(r"[^a-zA-Z0-9:]+", "_", name)
    if name and name[0].isdigit():
        name = "_" + name
    unit = re.sub(r"\{[^}]*\}", "", unit)
    suffix = UNITS.get(unit, re.sub(r"[^a-zA-Z0-9]+", "_", unit).strip("_"))
    counter = kind in {"Counter", "ObservableCounter"}
    stem = name.removesuffix("_total") if counter else name
    if suffix and not stem.endswith(suffix):
        name += "_" + suffix
    if counter and not name.endswith("_total"):
        name += "_total"
    if kind == "Histogram":
        return [name + suffix for suffix in ("_bucket", "_sum", "_count")]
    return [name]


def read_views(root):
    code = source_code(read_text(root, VIEWS))
    constants = {name: string_literal(token, VIEWS) for name, token in CS_CONSTANT.findall(code)}
    arms = []
    for arm in VIEW_ARM.finditer(code):
        selector, guard, tags = arm.groups()
        meters = {string_literal(token, VIEWS) for token in re.findall(DOUBLE_QUOTED, selector)}
        if selector.startswith("Camera"):
            require("Camera" in constants, VIEWS, "missing Camera meter prefix")
            meters = {constants["Camera"] + name for name in meters}
        tag_keys = {label_key(string_literal(token, VIEWS), VIEWS)
                    for token in re.findall(DOUBLE_QUOTED, tags)}
        require(guard is None or VIEW_GUARD.fullmatch(guard), VIEWS, f"unsupported metric view guard {guard!r}")
        names = tuple(string_literal(token, VIEWS) for token in re.findall(DOUBLE_QUOTED, guard or ""))
        prefix = guard is not None and guard.startswith("name.StartsWith(")
        arms.append((meters, names, prefix, tag_keys))
    require(arms and not arms[-1][0], VIEWS, "expected a metric view switch with a default")
    literals = {string_literal(token, VIEWS) for token in re.findall(DOUBLE_QUOTED, code)}
    return arms, literals


def view_labels(views, meter, name):
    for meters, names, prefix, tags in views:
        if meters and meter not in meters:
            continue
        if names and not (name.startswith(names) if prefix else name in names):
            continue
        return tags
    return set()


def prometheus_labels(tags):
    return {re.sub(r"[^a-zA-Z0-9_]", "_", tag) for tag in tags}


def instrument_sources(root):
    src = repository_path(root, Path("src"), directory=True)

    def walk_error(error):
        raise ContractError(f"src: {error.strerror}") from error

    for project in sorted(src.iterdir()):
        if not (project.name == "HVO.SkyMonitor.CameraAgent"
                or project.name.startswith("HVO.SkyMonitor.CameraAgent.")):
            continue
        project_path = repository_path(root, project.relative_to(root), directory=True)
        for directory, subdirs, files in os.walk(project_path, onerror=walk_error):
            subdirs[:] = sorted(set(subdirs) - {"bin", "obj"})
            for subdir in subdirs:
                repository_path(root, (Path(directory) / subdir).relative_to(root), directory=True)
            for filename in sorted(files):
                if not filename.endswith(".cs"):
                    continue
                path = (Path(directory) / filename).relative_to(root)
                text = read_text(root, path)
                if "Create" not in text:
                    continue
                code = source_code(text)
                calls = [match for match in CS_CALL.finditer(code) if match[1]]
                if calls:
                    constants = {name: string_literal(token, path) for name, token in CS_CONSTANT.findall(code)}
                    yield path, code, calls, constants


def source_instrument(kind, arguments, constants, location):
    name = constant_string(re.sub(r"^name\s*:\s*", "", arguments[0]), constants, location)
    require(name, location, "empty instrument name")
    unit_index = 2 if kind.startswith("Observable") else 1
    unit = arguments[unit_index] if len(arguments) > unit_index else ""
    if re.match(r"[a-zA-Z_]\w*\s*:", unit):
        unit = ""
    unit = next((arg.split(":", 1)[1].strip() for arg in arguments if re.match(r"^unit\s*:", arg)), unit)
    unit = "" if unit in {"", "null", "default"} else constant_string(unit, constants, location)
    return name, unit


def build_catalog(root):
    views, literals = read_views(root)
    sources = list(instrument_sources(root))
    qualified = {f"{path.stem}.{name}": value for path, _, _, constants in sources
                 for name, value in constants.items()}
    series = external_series(views, literals)
    instruments = set()
    meters = set()
    tag_keys = {tag for _, _, _, tags in views for tag in tags}
    for path, code, calls, constants in sources:
        constants = qualified | constants
        source_meters = {constant_string(match[1], constants, path)
                         for match in CS_METER.finditer(code) if match[1]}
        require(len(source_meters) == 1, path, "expected one identifiable Meter name in the instrument source")
        meter = source_meters.pop()
        meters.add(meter)
        tags = {label_key(string_literal(match[1], path), path)
                for match in CS_TAG.finditer(code) if match[1]}
        tag_keys.update(tags)
        for call in calls:
            location = f"{path}:{code.count(chr(10), 0, call.start()) + 1}"
            kind = call[1]
            arguments = source_arguments(code, call.end(), location)
            name, unit = source_instrument(kind, arguments, constants, location)
            instruments.add((meter, name))
            exported = prometheus_labels(tags & view_labels(views, meter, name)) | {"otel_metric_overflow"}
            for metric in series_names(name, unit, kind):
                labels = series.setdefault(metric, set())
                labels.update(exported)
                if kind == "Histogram" and metric.endswith("_bucket"):
                    labels.add("le")
    require(instruments, "src", "no CameraAgent Meter instruments found")
    counts = {"source_meters": len(meters), "source_instruments": len(instruments), "source_tag_keys": len(tag_keys)}
    return series, counts


def external_series(views, literals):
    result = {}
    for name, tags in RUNTIME_SERIES.items():
        allowed = prometheus_labels(view_labels(views, "System.Runtime", name))
        result[name] = tags & allowed | {"otel_metric_overflow"}
    result.update({name: {"name"} for name in CADVISOR_SERIES})
    result.update({name: set() for name in (
        "up", "scrape_duration_seconds", "scrape_samples_scraped",
        "scrape_samples_post_metric_relabeling", "scrape_series_added",
    )})
    for name in ("aspnetcore.components.circuit.active", "aspnetcore.components.circuit.connected",
                 "aspnetcore.components.circuit.duration", "http.server.request.duration"):
        if name not in literals:
            continue
        http = name.startswith("http.")
        meter = "Microsoft.AspNetCore.Hosting" if http else "Microsoft.AspNetCore.Components.Server.Circuits"
        kind = "Histogram" if name.endswith(".duration") else "UpDownCounter"
        for metric in series_names(name, "s" if kind == "Histogram" else "", kind):
            result[metric] = prometheus_labels(view_labels(views, meter, name)) | {"otel_metric_overflow"}
            if kind == "Histogram" and metric.endswith("_bucket"):
                result[metric].add("le")
    return result

PROM_DURATION = r"(?:[0-9]+(?:ms|[ywdhms]))+"
PROM_TOKEN = re.compile(
    rf"\s+|{DOUBLE_QUOTED}|\[(?:{PROM_DURATION})(?::(?:{PROM_DURATION})?)?\]"
    r"|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?"
    rf"|{METRIC.pattern}|!=|==|=~|!~|>=|<=|[{{}}(),=><+*/%^@-]"
)
GROUP_MODIFIERS = frozenset({"by", "without", "on", "ignoring", "group_left", "group_right"})
PROM_KEYWORDS = GROUP_MODIFIERS | {"and", "or", "unless", "bool", "offset", "inf", "nan"}
LABEL_FUNCTIONS = {"label_join", "label_replace"}


def prom_tokens(expression, location):
    tokens = []
    position = 0
    while position < len(expression):
        match = PROM_TOKEN.match(expression, position)
        require(match, location, f"unsupported PromQL token at column {position + 1}")
        if not match[0].isspace():
            tokens.append(match[0])
        position = match.end()
    return tokens


def vector_selector(tokens, index, name, location, *, allow_anonymous=False):
    """Read a literal metric selector and return its name, label keys and end."""
    labels = set()
    if tokens[index:index + 1] == ["{"]:
        index += 1
        while tokens[index:index + 1] != ["}"]:
            require(index + 3 < len(tokens), location, "unterminated PromQL label matcher")
            label, operator, value = tokens[index:index + 3]
            require(LABEL.fullmatch(label) and operator in {"=", "!=", "=~", "!~"}
                    and re.fullmatch(DOUBLE_QUOTED, value), location, "invalid PromQL label matcher")
            if label == "__name__":
                require(name is None and operator == "=", location, "expected a literal metric name")
                name = string_literal(value, location)
            else:
                labels.add(label_key(label, location))
            index += 3
            if tokens[index] == "}":
                break
            require(tokens[index] == ",", location, "expected a comma between PromQL label matchers")
            index += 1
        index += 1
    require((name is None and allow_anonymous) or (name and METRIC.fullmatch(name)),
            location, "expected a literal metric name")
    return name, labels, index


def sample_selector(expression, location, *, allow_anonymous=False):
    tokens = prom_tokens(nonempty_text(expression, location), location)
    named = bool(METRIC.fullmatch(tokens[0]))
    name, labels, end = vector_selector(tokens, int(named), tokens[0] if named else None,
                                        location, allow_anonymous=allow_anonymous)
    require(end == len(tokens), location, "expected exactly one sample selector")
    return name, labels


def label_function(tokens, opening, function, location):
    # PromQL takes a destination label and sometimes source label names as strings.
    # Work with tokens so commas inside vector selectors and nested calls stay local.
    arguments = []
    start = opening + 1
    depth = 0
    for index in range(start, len(tokens)):
        token = tokens[index]
        if depth == 0 and token in {",", ")"}:
            arguments.append(tokens[start:index])
            start = index + 1
            if token == ")":
                break
        elif token in {"(", "{"}:
            depth += 1
        elif token in {")", "}"}:
            depth -= 1
    if function == "count_values":
        require(len(arguments) == 2, location, "count_values needs two arguments")
        label_arguments = arguments[:1]
    elif function == "label_replace":
        require(len(arguments) == 5, location, "label_replace needs five arguments")
        label_arguments = [arguments[1], arguments[3]]
    else:
        require(len(arguments) >= 4, location, "label_join needs a source label")
        label_arguments = [arguments[1], *arguments[3:]]
    names = []
    for argument in label_arguments:
        require(len(argument) == 1 and re.fullmatch(DOUBLE_QUOTED, argument[0]), location,
                "expected a literal PromQL label argument")
        name = label_key(string_literal(argument[0], location), location)
        require(LABEL.fullmatch(name), location, "invalid PromQL label argument")
        names.append(name)
    return names[0], names[1:]


def read_grouping_labels(tokens, opening, location):
    require(tokens[opening:opening + 1] == ["("], location, "expected a PromQL grouping label list")
    labels = set()
    index = opening + 1
    while tokens[index:index + 1] != [")"]:
        require(index + 1 < len(tokens) and LABEL.fullmatch(tokens[index]),
                location, "invalid PromQL grouping label list")
        labels.add(label_key(tokens[index], location))
        index += 1
        if tokens[index] == ")":
            break
        require(tokens[index] == ",", location, "expected a comma between PromQL grouping labels")
        index += 1
    return labels, index + 1


def query_references(expression, location):
    tokens = prom_tokens(nonempty_text(expression, location), location)
    metrics = {}
    grouping_labels = set()
    new_labels = set()
    depth = 0
    index = 0
    while index < len(tokens):
        token = tokens[index]
        keyword = token.lower()
        following = tokens[index + 1] if index + 1 < len(tokens) else ""
        aggregate_group = following.lower() in {"by", "without"}
        index += 1
        if token == "(":
            depth += 1
        elif token == ")":
            depth -= 1
            require(depth >= 0, location, "unmatched PromQL parenthesis")
        elif keyword in GROUP_MODIFIERS and following == "(":
            labels, index = read_grouping_labels(tokens, index, location)
            grouping_labels.update(labels)
        elif (keyword == "count_values" and (following == "(" or aggregate_group)
              or token in LABEL_FUNCTIONS and following == "("):
            if aggregate_group:
                labels, index = read_grouping_labels(tokens, index + 1, location)
                grouping_labels.update(labels)
                require(tokens[index:index + 1] == ["("], location, "expected count_values arguments")
            destination, sources = label_function(tokens, index, keyword, location)
            new_labels.add(destination)
            grouping_labels.update(sources)
        elif token == "{" or METRIC.fullmatch(token) and following == "{":
            anonymous = token == "{"
            name, labels, index = vector_selector(tokens, index - anonymous,
                                                   None if anonymous else token, location)
            metrics.setdefault(name, set()).update(labels)
        elif METRIC.fullmatch(token) and keyword not in PROM_KEYWORDS:
            if following != "(" and not aggregate_group:
                metrics.setdefault(token, set())
        elif token == "}":
            raise ContractError(f"{location}: unmatched PromQL matcher brace")
    require(depth == 0 and metrics, location, "expected balanced PromQL with a literal series reference")
    return metrics, grouping_labels, new_labels


def ensure_labels(labels, allowed, location):
    unknown = sorted(labels - allowed)
    require(not unknown, location, f"unknown label(s): {', '.join(unknown)}")


def verify_series(name, labels, catalog, used, location):
    require(name in catalog, location, f"unknown metric {name!r}")
    allowed = catalog[name] | SCRAPE_LABELS
    ensure_labels(labels, allowed, f"{location} ({name})")
    used.add(name)
    return allowed


def verify_references(references, catalog, used, location):
    metrics, grouping_labels, new_labels = references
    available = set(new_labels)
    for name, labels in metrics.items():
        available.update(verify_series(name, labels, catalog, used, location))
    ensure_labels(grouping_labels, available, location)
    return available


def rule_files(document, filename):
    require(document.get("rule_files") == [RULES], filename,
            f"rule_files must reference only the local {RULES!r} filename")


def duration_ms(value, location):
    text = nonempty_text(value, location)
    require(re.fullmatch(PROM_DURATION, text), location, "invalid Prometheus duration")
    units = {"y": 31536000000, "w": 604800000, "d": 86400000, "h": 3600000,
             "m": 60000, "s": 1000, "ms": 1}
    parts = re.findall(r"([0-9]+)(ms|[ywdhms])", text)
    sizes = [units[unit] for _, unit in parts]
    require(all(left > right for left, right in zip(sizes, sizes[1:])), location,
            "duration units must be unique and descending")
    try:
        duration = sum(int(count) * units[unit] for count, unit in parts)
    except ValueError as error:
        raise ContractError(f"{location}: Prometheus duration is too large") from error
    require(duration <= (2**63 - 1) // 1_000_000, location, "Prometheus duration is too large")
    return duration


def positive_duration_ms(value, location):
    duration = duration_ms(value, location)
    require(duration > 0, location, "duration must be positive")
    return duration


def scrape_interval(value, location):
    interval = duration_ms(value, location)
    require(15_000 <= interval <= 30_000, location, "scrape interval must be 15–30 seconds")
    return interval


def verify_scrape_timeout(config, interval, location):
    if "scrape_timeout" in config:
        require(positive_duration_ms(config["scrape_timeout"], location) <= interval, location,
                "scrape timeout must not exceed scrape interval")


def verify_scrape(config):
    location = "prometheus.yml"
    rule_files(config, location)
    global_config = mapping(config.get("global"), f"{location} global")
    global_interval = scrape_interval(global_config.get("scrape_interval"), f"{location} global.scrape_interval")
    verify_scrape_timeout(global_config, global_interval, f"{location} global.scrape_timeout")
    if "evaluation_interval" in global_config:
        positive_duration_ms(global_config["evaluation_interval"], f"{location} global.evaluation_interval")
    label_mapping(global_config.get("external_labels", {}), f"{location} global.external_labels")
    jobs = set()
    for config_job in items(config.get("scrape_configs"), f"{location} scrape_configs"):
        job = mapping(config_job, f"{location} scrape job")
        name = nonempty_text(job.get("job_name"), f"{location} job_name")
        where = f"{location} job {name!r}"
        require(name not in jobs, where, "duplicate scrape job")
        jobs.add(name)
        interval = global_interval
        if "scrape_interval" in job:
            interval = scrape_interval(job["scrape_interval"], f"{where} scrape_interval")
        verify_scrape_timeout(job, interval, f"{where} scrape_timeout")
        if name in {"cameraagent", "cameraagent-host"}:
            limit = job.get("sample_limit")
            maximum = 16000 if name == "cameraagent" else 256
            require(type(limit) is int and 0 < limit <= maximum, where,
                    f"sample_limit must be 1–{maximum}")
        for static in items(job.get("static_configs", []), f"{where} static_configs", allow_empty=True):
            static = mapping(static, f"{where} static entry")
            for target in items(static.get("targets"), f"{where} targets"):
                nonempty_text(target, f"{where} target")
            label_mapping(static.get("labels", {}), f"{where} static labels")
        for key in ("relabel_configs", "metric_relabel_configs"):
            for relabel in items(job.get(key, []), f"{where} {key}", allow_empty=True):
                relabel = mapping(relabel, f"{where} {key} entry")
                if "action" in relabel:
                    action_location = f"{where} {key} action"
                    action = nonempty_text(relabel["action"], action_location)
                    require(action.lower() != "labelmap", action_location, "dynamic label names are unsupported")
                if "target_label" in relabel:
                    label = label_key(nonempty_text(relabel["target_label"], where), where)
                    require(LABEL.fullmatch(label), where, f"invalid target_label {label!r}")
    require("cameraagent" in jobs, location, "missing cameraagent scrape job")
    return jobs


def verify_rules(document, catalog, used):
    groups = set()
    recordings = {}
    alerts = {}
    for group in items(document.get("groups"), f"{RULES} groups"):
        group = mapping(group, f"{RULES} group")
        name = nonempty_text(group.get("name"), f"{RULES} group name")
        require(name not in groups, RULES, f"duplicate group {name!r}")
        groups.add(name)
        for rule in items(group.get("rules"), f"{RULES} group {name!r} rules"):
            rule = mapping(rule, f"{RULES} rule")
            require(("record" in rule) != ("alert" in rule), RULES, "rule needs one record or alert name")
            rule_name = nonempty_text(rule.get("record", rule.get("alert")), f"{RULES} rule name")
            where = f"{RULES} {rule_name}"
            require(METRIC.fullmatch(rule_name), where, "invalid rule name")
            require(rule_name not in recordings and rule_name not in alerts and rule_name not in catalog,
                    where, "duplicate rule or metric name")
            references = query_references(rule.get("expr"), where)
            labels = label_mapping(rule.get("labels", {}), f"{where} labels")
            if "record" in rule:
                recordings[rule_name] = (references, labels)
            else:
                alerts[rule_name] = (references, rule)
                if "for" in rule:
                    duration_ms(rule["for"], f"{where} for")
                mapping(rule.get("annotations", {}), f"{where} annotations")
    try:
        order = list(TopologicalSorter({
            name: references[0].keys() & recordings.keys()
            for name, (references, _) in recordings.items()
        }).static_order())
    except CycleError as error:
        raise ContractError(f"{RULES}: recording rule cycle: {' -> '.join(error.args[1])}") from error
    for name in order:
        references, labels = recordings[name]
        catalog[name] = verify_references(references, catalog, used, f"{RULES} {name}") | labels.keys()
    alert_contracts = {}
    for name, (references, rule) in alerts.items():
        available = verify_references(references, catalog, used, f"{RULES} {name}")
        alert_contracts[name] = (rule, available | rule.get("labels", {}).keys())
    return recordings, alert_contracts


def verify_rule_tests(document, alerts, catalog, used):
    rule_files(document, RULE_TESTS)
    positive_duration_ms(document.get("evaluation_interval"), f"{RULE_TESTS} evaluation_interval")
    covered = set()
    alert_cases = expression_cases = 0
    for index, test in enumerate(items(document.get("tests"), f"{RULE_TESTS} tests"), 1):
        where = f"{RULE_TESTS} test {index}"
        test = mapping(test, where)
        positive_duration_ms(test.get("interval"), f"{where} interval")
        for sample in items(test.get("input_series"), f"{where} input_series"):
            sample = mapping(sample, f"{where} input series")
            name, labels = sample_selector(sample.get("series"), where)
            verify_series(name, labels, catalog, used, where)
            nonempty_text(sample.get("values"), f"{where} input series values")
        for case in items(test.get("promql_expr_test", []), f"{where} promql_expr_test", allow_empty=True):
            case = mapping(case, f"{where} expression case")
            duration_ms(case.get("eval_time"), f"{where} expression eval_time")
            references = query_references(case.get("expr"), where)
            available = verify_references(references, catalog, used, where)
            for sample in items(case.get("exp_samples", []), f"{where} exp_samples", allow_empty=True):
                sample = mapping(sample, f"{where} expected sample")
                name, labels = sample_selector(sample.get("labels"), where, allow_anonymous=True)
                ensure_labels(labels, available, f"{where} expected sample")
                if name is not None:
                    require(name in references[0], where, f"unexpected sample metric {name!r}")
                require(type(sample.get("value")) in (int, float), where, "expected a numeric sample value")
            expression_cases += 1
        for case in items(test.get("alert_rule_test", []), f"{where} alert_rule_test", allow_empty=True):
            case = mapping(case, f"{where} alert case")
            name = nonempty_text(case.get("alertname"), f"{where} alertname")
            case_location = f"{where} {name}"
            require(name in alerts, case_location, "test references an unknown alert")
            duration_ms(case.get("eval_time"), f"{case_location} eval_time")
            expected = items(case.get("exp_alerts", []), f"{case_location} exp_alerts", allow_empty=True)
            for alert in expected:
                alert = mapping(alert, case_location)
                labels_location = f"{case_location} exp_labels"
                expected_labels = label_mapping(alert.get("exp_labels", {}), labels_location)
                if "alertname" in expected_labels:
                    require(expected_labels["alertname"] == name, labels_location, f"alertname must match {name!r}")
                rule, available = alerts[name]
                ensure_labels(expected_labels.keys(), available | {"alertname"}, labels_location)
                annotations = mapping(alert.get("exp_annotations", {}), f"{case_location} exp_annotations")
                rule_annotations = rule.get("annotations", {})
                require(annotations.keys() == rule_annotations.keys(), case_location,
                        "expected annotations must match the rule annotation keys")
                for key, value in rule_annotations.items():
                    if "{{" not in nonempty_text(value, f"{case_location} annotation {key}"):
                        require(annotations[key] == value, case_location,
                                f"expected annotation {key!r} differs from the alert rule")
            if expected:
                covered.add(name)
            alert_cases += 1
    missing = sorted(alerts.keys() - covered)
    require(not missing, RULE_TESTS, f"missing firing test coverage for {', '.join(missing)}")
    return alert_cases, expression_cases


def verify_dashboard(document, catalog, used):
    panels = queries = 0
    pending = deque(items(document.get("panels"), "dashboard.json panels"))
    while pending:
        panel = mapping(pending.popleft(), "dashboard.json panel")
        where = f"dashboard.json panel {panel.get('title', panel.get('id', panels + 1))!r}"
        panels += 1
        if "panels" in panel:
            pending.extend(items(panel["panels"], f"{where} panels", allow_empty=True))
        targets = panel.get("targets", [])
        for target in items(targets, f"{where} targets", allow_empty=panel.get("type") != "timeseries"):
            target = mapping(target, f"{where} target")
            location = f"{where} target {target.get('refId', '?')}"
            references = query_references(target.get("expr"), location)
            available = verify_references(references, catalog, used, location)
            legend = target.get("legendFormat", "")
            require(isinstance(legend, str), location, "legendFormat must be text")
            labels = {label_key(label.strip(), location) for label in re.findall(r"\{\{([^{}]+)\}\}", legend)}
            ensure_labels(labels, available, location)
            queries += 1
    require(queries, "dashboard.json", "missing Prometheus queries")
    return panels, queries


def verify(repo_root):
    root = Path(repo_root)
    require(".." not in root.parts and not root.is_symlink(), "--repo-root",
            "symlinks and parent traversal are not allowed")
    try:
        root = root.resolve(strict=True)
    except (OSError, RuntimeError) as error:
        raise ContractError(f"--repo-root: {error}") from error
    require(root.is_dir(), "--repo-root", "expected a repository directory")

    scrape = mapping(read_yaml(root, "prometheus.yml"), "prometheus.yml")
    rules = mapping(read_yaml(root, RULES), RULES)
    tests = mapping(read_yaml(root, RULE_TESTS), RULE_TESTS)
    dashboard = mapping(read_dashboard(root), "dashboard.json")
    jobs = verify_scrape(scrape)
    catalog, source_counts = build_catalog(root)
    used = set()
    recordings, alerts = verify_rules(rules, catalog, used)
    alert_cases, expression_cases = verify_rule_tests(tests, alerts, catalog, used)
    panels, queries = verify_dashboard(dashboard, catalog, used)
    return {
        "assets": 4,
        **source_counts,
        "referenced_series": len(used),
        "scrape_jobs": len(jobs),
        "recording_rules": len(recordings),
        "alert_rules": len(alerts),
        "alert_test_cases": alert_cases,
        "expression_test_cases": expression_cases,
        "dashboard_panels": panels,
        "dashboard_queries": queries,
    }


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--repo-root", type=Path, default=REPO_ROOT, help="checkout to verify")
    parser.add_argument("--json", action="store_true", help="emit a JSON result")
    args = parser.parse_args(argv)
    try:
        counts = verify(args.repo_root)
    except (ContractError, OSError) as error:
        if args.json:
            print(json.dumps({"ok": False, "error": str(error)}))
        else:
            print(f"CameraAgent observability contract failed: {error}", file=sys.stderr)
        return 1

    if args.json:
        print(json.dumps({"ok": True, "counts": counts}, sort_keys=True))
    else:
        print("CameraAgent observability contract passed")
        for key, value in counts.items():
            print(f"  {key.replace('_', ' ')}: {value}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

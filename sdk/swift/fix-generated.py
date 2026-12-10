#!/usr/bin/env python3
r"""
Post-generation patch for the Swift SDK.

Extracts large mapValuesToQueryItems dict literals into explicitly-typed
local variables to work around Swift's "compiler is unable to type-check
this expression in reasonable time" error on dicts with many entries.

Rewrites the escapes in validation patterns (StringRule(pattern: "...")) that
Swift string literals reject: the generator escapes a regex's slashes as \/,
JavaScript-style, and copies a regex escape such as \d through unchanged.

Makes the template's Decimal overloads on the keyed coding container protocols
internal. They code a Decimal as a string for the generated models, but as
public extension members they are visible in every file of a module that
imports the SDK, where overload resolution prefers them to the standard
library's generic encode and decode: that module's own Codable types then
write a Decimal as a string and fail to read one written as a number.

Writes the case names of integer enums in lowerCamelCase, the case style of a
string enum's cases. The generator takes an integer enum's case names verbatim
from x-enum-varnames, which hold the API's PascalCase member names
(sdk/filter-v4-spec.js).
"""
import re
import glob
import sys

root = sys.argv[1] if len(sys.argv) > 1 else "Sources"

PATTERN = re.compile(
    r"(localVariableUrlComponents\?\.queryItems = APIHelper\.mapValuesToQueryItems\()"
    r"(\[[\s\S]*?\])"
    r"(\))",
    re.MULTILINE,
)


RULE_PATTERN = re.compile(r'(pattern: ")((?:[^"\\]|\\.)*)(")')
# What may follow a backslash in a Swift string literal (\u is followed by {...}).
SWIFT_ESCAPES = set("0\\tnr\"'u")


def swift_escape(m: re.Match) -> str:
    char = m.group(1)
    if char == "/":
        return "/"
    if char in SWIFT_ESCAPES:
        return m.group(0)
    return "\\\\" + char


def swift_pattern(m: re.Match) -> str:
    return m.group(1) + re.sub(r"\\(.)", swift_escape, m.group(2)) + m.group(3)


DECIMAL_CODING = re.compile(
    r"public ((?:mutating )?func (?:encode|encodeIfPresent)\(_ value: Decimal\??,"
    r"|func (?:decode|decodeIfPresent)\(_ type: Decimal\.Type,)"
)
# encode, encodeIfPresent, decode and decodeIfPresent. Any other count means the template
# changed, and its Decimal overloads need looking at again before the SDK is published.
DECIMAL_CODING_OVERLOADS = 4

INT_ENUM = re.compile(r"(public enum \w+: Int(?:8|16|32|64)?, [^{\n]*\{\n)(.*?)(\n\})", re.DOTALL)
INT_ENUM_CASE = re.compile(r"^(\s*case )([A-Z]\w*)( = -?\d+)$", re.MULTILINE)
# Names a lowercased member must not take: the reserved words that cannot name a case without
# backticks, and none and some, which an optional of the enum would read as Optional's own
# cases, so that `value == .none` compiles and compares against nil.
UNUSABLE_CASE_NAMES = {
    "as", "associatedtype", "break", "case", "catch", "class", "continue", "default", "defer",
    "deinit", "do", "else", "enum", "extension", "fallthrough", "false", "fileprivate", "for",
    "func", "guard", "if", "import", "in", "init", "inout", "internal", "is", "let", "nil",
    "operator", "precedencegroup", "private", "protocol", "public", "repeat", "rethrows",
    "return", "self", "static", "struct", "subscript", "super", "switch", "throw", "throws",
    "true", "try", "typealias", "var", "where", "while", "none", "some",
}
# The leading capital, or a leading acronym such as the API of APIKey.
LEADING_CAPITALS = re.compile(r"[A-Z]+(?=[A-Z][a-z]|\d|$)|[A-Z]")


def lower_camel_case(m: re.Match) -> str:
    name = LEADING_CAPITALS.sub(lambda c: c.group(0).lower(), m.group(2), count=1)
    if name in UNUSABLE_CASE_NAMES:
        sys.exit(f"Integer enum member {m.group(2)} would become the Swift case {name}, which cannot be used.")
    return m.group(1) + name + m.group(3)


def lower_camel_case_cases(m: re.Match) -> str:
    return m.group(1) + INT_ENUM_CASE.sub(lower_camel_case, m.group(2)) + m.group(3)


def fix_file(path: str) -> int:
    with open(path) as f:
        src = f.read()

    counter = [0]

    def replacer(m: re.Match) -> str:
        entries = m.group(2)
        if entries.count("isExplode:") < 5:
            return m.group(0)
        counter[0] += 1
        varname = f"_qp{counter[0]}"
        typed = f"let {varname}: [String: (wrappedValue: (any Sendable)?, isExplode: Bool)] = {entries}"
        assign = f"localVariableUrlComponents?.queryItems = APIHelper.mapValuesToQueryItems({varname})"
        return f"{typed}\n        {assign}"

    patched = RULE_PATTERN.sub(swift_pattern, PATTERN.sub(replacer, src))
    patched, decimal_overloads = DECIMAL_CODING.subn(r"\1", patched)
    patched = INT_ENUM.sub(lower_camel_case_cases, patched)
    if patched != src:
        with open(path, "w") as f:
            f.write(patched)
        print(f"Patched: {path}")
    return decimal_overloads


decimal_overloads = sum(
    fix_file(swift_file) for swift_file in glob.glob(f"{root}/**/*.swift", recursive=True)
)
if decimal_overloads != DECIMAL_CODING_OVERLOADS:
    sys.exit(
        f"Found {decimal_overloads} public Decimal coding overloads, expected "
        f"{DECIMAL_CODING_OVERLOADS}: the generator's Extensions template has changed, "
        "or these sources were patched already."
    )

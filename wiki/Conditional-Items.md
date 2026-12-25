# Conditional Items

A conditional item is a block inside a manifest whose item lists apply only when an
expression about the device evaluates to true. This page covers the syntax, the
operators, how conditions attach to a manifest, worked examples for the common cases, and
— in its own section — the limitations you need to know before you write one.

The values a condition can test are listed in
[Conditional-Facts-Reference](Conditional-Facts-Reference).

## Shape in a manifest

`conditional_items` is a list. Each entry has exactly five keys: a `condition` string and
up to four item lists.

```yaml
name: design-lab
catalogs:
  - Production
managed_installs:
  - ExampleBaseAgent
conditional_items:
  - condition: arch == "x64" AND os_build_number >= 22000
    managed_installs:
      - ExampleModernApp
    managed_uninstalls:
      - ExampleLegacyApp
    managed_updates:
      - ExampleBrowser
    optional_installs:
      - ExampleUtility
```

Those four lists, and a [nested `conditional_items`](#nested-conditional_items), are all a
conditional block can hold. `default_installs`, `featured_items`, `catalogs` and
`included_manifests` are manifest-level keys and have no effect inside one — they are
silently dropped.

Items produced by a matched conditional are ordinary manifest items. They are attributed
to the manifest that contained the conditional, and they take part in the same
[action precedence](Manifests#action-precedence) as everything else.

`condition` is always a single string. There is no dictionary form
(`condition: {key:, operator:, value:}`), and no plural `conditions:` list with a
`condition_type: AND|OR`. Express all the logic in the one string.

## When conditions are evaluated

All conditional blocks in the manifest tree are deferred until the whole tree has been
walked, then evaluated together. That ordering matters for one fact in particular: by the
time any condition runs, the `catalogs` fact holds the complete catalog set contributed by
every manifest in the tree, not just the ones read so far.

Device facts are collected once per run, before evaluation. If fact collection fails
entirely, the run continues against a minimal set — hostname, architecture, OS version,
catalogs, plus `machine_type` of `desktop` and `machine_model` of `Unknown` — so
conditions still evaluate rather than aborting the run.

A blank or whitespace-only `condition` is skipped: the block contributes nothing.

## Grammar

```
expression    -> orExpression
orExpression  -> andExpression ( "OR" andExpression )*
andExpression -> notExpression ( "AND" notExpression )*
notExpression -> "NOT" notExpression | primary
primary       -> comparison | "(" expression ")" | anyExpression
anyExpression -> "ANY" fact operator value
comparison    -> fact operator value | fact "IN" list
list          -> "[" [ value ( "," value )* ] "]" | "{" [ value ( "," value )* ] "}"
```

Precedence is `NOT`, then `AND`, then `OR`. Use parentheses whenever a mixed expression
would otherwise be ambiguous to a reader — `a OR b AND c` means `a OR (b AND c)`, which is
rarely what someone skim-reading the manifest assumes.

`AND`, `OR`, `NOT`, `ANY` and the word forms of the operators are case-insensitive.
Built-in fact names are case-insensitive too; custom fact names must be written in
lowercase, as described in
[Conditional-Facts-Reference](Conditional-Facts-Reference#custom-facts).

A single `=` is read the same as `==`. There is no `&&` or `||`.

Values may be single-quoted, double-quoted, or bare. A bare value starts with a letter,
digit or underscore and may also contain hyphens and dots, so `ENG-LAB` and `10.0.26100`
need no quotes. **Quote any value containing a space, a backslash, an asterisk or any other
punctuation**, and any value that is itself a word of the language, such as `and` or `in`.
An unquoted `machine_model == Example Desktop 7090` does not parse.

## Operators

| Operator | Word form | Behaviour |
|---|---|---|
| `==` | `EQUALS` | Case-insensitive equality. Against a list fact this is **membership**: `catalogs == "Staging"` is true when the list contains `Staging`. |
| `!=` | `NOT_EQUALS` | Negation of the above. |
| `CONTAINS` | — | Case-insensitive substring. Against a list fact, true if any element contains the substring. |
| `DOES_NOT_CONTAIN` | — | Negation of `CONTAINS`. |
| `BEGINSWITH` | — | Case-insensitive prefix match. Not list-aware — a list fact is stringified first. |
| `ENDSWITH` | — | Case-insensitive suffix match. Not list-aware. |
| `LIKE` | — | Case-insensitive wildcard match against the whole value. `*` matches any run of characters and `?` exactly one. With no wildcard it is an exact match. Not list-aware. |
| `IN` | — | True when the value equals one of the entries in a list. See [IN and lists](#in-and-lists). |
| `>` `<` `>=` `<=` | `GREATER_THAN`, `LESS_THAN`, `GREATER_THAN_OR_EQUAL`, `LESS_THAN_OR_EQUAL` | Numeric comparison when both sides parse as numbers, otherwise a case-insensitive string comparison. |
| `ANY` | — | Prefix form over a list fact: `ANY <fact> <operator> <value>`. |

`ANY` iterates a list fact and is true if any element satisfies the comparison. It
supports only `==`/`EQUALS`, `!=`/`NOT_EQUALS` and `CONTAINS` as sub-operators; every
other operator returns false for every element. A fact that is not a list, or that does
not exist, makes the whole `ANY` expression false.

An unknown fact name resolves to nothing, and nothing stringifies to the empty string.
So `unknownfact == ""` is true and `unknownfact != "x"` is true. There is no
"undefined fact" error — a typo in a fact name produces a condition that quietly matches
or quietly does not, depending on which way you wrote it.

A condition the parser cannot handle is evaluated as **false**, and the client prints a
warning naming the condition and the error. A malformed condition never fails the run; it
simply never matches, and the items under it never deploy.

## IN and lists

`IN` takes a list in square brackets or braces. The entries may be quoted or bare, and are
compared without regard to case:

```yaml
conditional_items:
  - condition: domain IN ["CORP", "EDU", "RESEARCH"]
    managed_installs:
      - ExampleApp
```

A single comma-separated string, `domain IN "CORP,EDU,RESEARCH"`, is also read. Use the list
form when an entry contains a comma.

A list in parentheses, a missing closing bracket, a missing comma and a trailing comma are
parse errors, so the whole condition is false.

`IN` tests a fact that holds one value. It does not work on a list fact such as `catalogs` or
`gpu_vendors`, and `ANY` does not accept it. Use `ANY` with `==`, joined by `OR`, for those.

## Worked examples

### Architecture

Architecture values are `x64`, `x86`, `ARM64` and `ARM`. Comparison is case-insensitive,
so either casing works.

```yaml
conditional_items:
  - condition: arch == "arm64"
    managed_installs:
      - ExampleAppArm64
  - condition: arch == "x64"
    managed_installs:
      - ExampleAppX64
```

### OS version

`os_vers_major`, `os_vers_minor` and `os_build_number` are integers, so the comparison
operators are genuinely numeric here.

Test the **build number**, not the major version. `os_vers_major` is the kernel major
version, which is `10` on both Windows 10 and Windows 11, so `os_vers_major >= 11` never
matches anything. The Windows 11 boundary is build 22000.

```yaml
conditional_items:
  - condition: os_build_number >= 22000
    managed_installs:
      - ExampleModernApp
  - condition: os_build_number < 22000
    managed_installs:
      - ExampleLegacyApp
```

### Hostname pattern

`CONTAINS`, `BEGINSWITH` and `LIKE` cover most naming schemes. Build an OR chain across the
naming patterns that identify a role. `LIKE` handles a pattern with a wildcard in the middle,
as in `hostname LIKE "LAB-??-01"`.

```yaml
conditional_items:
  - condition: hostname BEGINSWITH "LAB-" OR hostname BEGINSWITH "STUDIO-"
    managed_installs:
      - ExampleImageEditor
      - ExampleVectorEditor
  - condition: hostname BEGINSWITH "WS-" AND NOT hostname CONTAINS "KIOSK"
    optional_installs:
      - ExampleDiagramTool
```

### Machine type

`machine_type` is one of `laptop`, `desktop`, `virtual`, `server`.

```yaml
conditional_items:
  - condition: machine_type == "laptop"
    managed_installs:
      - ExampleVpnClient
  - condition: machine_type == "virtual"
    managed_uninstalls:
      - ExampleGpuDriverPack
```

### Domain membership

`joined_type` is the more useful fact of the two — it distinguishes a directory-joined
device from a cloud-joined or hybrid one. `domain` holds the directory domain name, and
`isdomainjoined` is a plain boolean.

```yaml
conditional_items:
  - condition: joined_type == "hybrid" OR joined_type == "domain"
    managed_installs:
      - ExampleDirectoryTools
  - condition: joined_type == "workgroup"
    managed_installs:
      - ExampleStandaloneAgent
  - condition: domain == "contoso"
    optional_installs:
      - ExampleInternalPortal
```

### Hardware

```yaml
conditional_items:
  - condition: ram_total_gb >= 32 AND ANY gpu_vendors CONTAINS "NVIDIA"
    managed_installs:
      - ExampleRenderPlugin
  - condition: npu_available == true
    optional_installs:
      - ExampleLocalInference
  - condition: gpu_pci_ids CONTAINS "DEV_24B0"
    managed_installs:
      - ExampleWorkstationGpuDriver
```

### Catalog assignment

`catalogs` is a list, so use `ANY` — or `==`, which behaves as membership against a list.

```yaml
conditional_items:
  - condition: ANY catalogs == "Testing"
    optional_installs:
      - ExampleBetaTool
  - condition: NOT (ANY catalogs == "Testing")
    managed_installs:
      - ExampleStableTool
```

## Nested `conditional_items`

A conditional block can contain another, to any depth. The inner block is evaluated only when
the outer one matches, so this deploys `ExampleDevTools` to `WS-` computers in the `CORP`
domain:

```yaml
conditional_items:
  - condition: domain == "CORP"
    managed_installs:
      - ExampleCorpApp
    conditional_items:
      - condition: hostname BEGINSWITH "WS-"
        managed_installs:
          - ExampleDevTools
```

A block that only groups others still needs its own `condition`: a block with a blank one is
skipped together with everything nested in it.

The same logic can be written flat, with each level of nesting as another conjunct:

```yaml
conditional_items:
  - condition: domain == "CORP"
    managed_installs:
      - ExampleCorpApp
  - condition: domain == "CORP" AND hostname BEGINSWITH "WS-"
    managed_installs:
      - ExampleDevTools
```

## Testing a condition

Conditions are evaluated during an ordinary run, so the safe way to test one is a
check-only session, which resolves manifests and reports what would happen without
installing anything:

```powershell
sudo managedsoftwareupdate -v --checkonly
```

The verbose output reports whether each block matched and attributes every resulting item to
the manifest that produced it. It also prints the hardware facts collected for the run: machine
model and type, GPU details and architecture.

Build expressions up rather than writing them whole. Start with the single comparison you
are least sure of, confirm it matches, then add conjuncts. A condition that cannot be parsed is false, like one
that does not match; the `Error evaluating condition` warning is what tells them apart.

## Conditions on a package

`installable_condition` in a pkgsinfo is a condition the computer has to meet for that package
to be installed. It uses the same syntax and facts as a manifest condition, and it applies
whichever manifest asks for the package.

```yaml
name: ExampleDriver
version: "2.0"
installable_condition: ANY gpu_vendors == "NVIDIA"
```

- With several versions of a package in the catalogs, the client uses the highest one whose
  condition the computer meets. A new version can be limited to some computers this way, while
  the others stay on the previous one.
- When the computer meets none of them, the package is not installed, updated, downloaded or
  offered in Managed Software Center. The log says which condition was not met.
- If the package is already installed, it stays listed and can still be removed.
- A package that requires it is installed without it.
- A condition that cannot be read counts as not met, and the client prints a warning.

Clients released before this key existed ignore it and install the package. If some of your
computers still run one, set `minimum_cimian_version` too, which those clients already obey.

## See also

- [Conditional-Facts-Reference](Conditional-Facts-Reference)
- [Manifests](Manifests)
- [Client-Identifier-Resolution](Client-Identifier-Resolution)
- [Using-Catalogs](Using-Catalogs)
- [managedsoftwareupdate](managedsoftwareupdate)
- [Troubleshooting](Troubleshooting)

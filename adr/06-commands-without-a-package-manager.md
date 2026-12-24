# 06 - Commands installed without a package manager

## Problem

Some commands on `PATH` come from a vendor's own installer (`git-lfs`, `llama`, `uv`). They leave no version on
disk and no package manager lists them. A fixed list of known tools does not scale: each new tool needs a code
change, and a tool that is not on the list stays hidden.

## Decision

`StandaloneCliScanner` looks at every command on `PATH`, except:

- the folders of macOS itself;
- commands that a package manager, an app bundle or another scanner covers.

It looks up each name in Homebrew's local command list (`executables.txt`):

- **The name is in exactly one formula:** the scanner runs the command with `--version` and compares the result
  with the formula's `stable_version`. The row names the formula.
- **Any other name:** the command is listed with "no update source" and is never run.

Several commands of one formula share one row.

## Safety

The scanner runs a program only because its name matches, so these rules apply:

- Only compiled programs run, never scripts.
- A program with the setuid or setgid flag never runs, because it gets the rights of its owner.
- The program gets no keyboard input and is stopped after 5 seconds.

## Trade-offs

- A name does not prove the product. A different tool with the same name is compared with the wrong formula, and
  the row shows which one. A proof from the output does not work: `llama --version` does not print its name.
- Casks are not used. Many casks share a command name, so a tool that only a cask ships has no update source.
- A folder with many commands of one product, such as a TeX installation, adds one row for each command.

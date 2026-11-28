# Clix.exe (test fixture)

A compiled VB6 game used to test `rpa vbinfo` (`src/Rpa.Vb6`). It has standard controls, windowless
Labels, Shapes and Lines, control arrays and menus.

- Source: https://github.com/milihwork/clix-vb6 (commit 5baa61b), file `bin/Clix.exe`
- Author: Mili Hunjic. License: MIT, see `LICENSE` and `NOTICE` in this folder.
- The exe was built from an older version of the source in that repo: for example, it has no `frmInfoBall`
  frame. Tests assert what is in the exe, not what is in the repo's `.frm` files.

The file is only read by the tests, never executed.

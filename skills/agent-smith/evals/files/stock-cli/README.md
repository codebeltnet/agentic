# stock

`stock export` prints the current stock as a table for people. `stock export --json` prints one JSON document that the nightly replenishment job pipes into its importer.

| Exit code | Meaning |
| --- | --- |
| 0 | The export succeeded, also when the cache was cold |
| 2 | Unknown command or option |
| 3 | The stock file could not be read |

The stock file is `stock.csv` in the current directory, or the path in `STOCK_FILE`.

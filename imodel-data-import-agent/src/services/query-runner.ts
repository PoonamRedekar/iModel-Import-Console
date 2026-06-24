/*---------------------------------------------------------------------------------------------
 * ECSql execution helper.
 *
 * Wraps db.createQueryReader and maps each row's positional values onto the known output
 * column names (the same names the query builders emit), producing string-keyed records.
 * Positional access (row.toArray) matches how extractor.ts already reads rows and avoids
 * any alias-casing ambiguity.
 *--------------------------------------------------------------------------------------------*/
import type { IModelDb } from "@itwin/core-backend";

/** Run an ECSql query and return rows as { columnName: stringValue|null }. */
export async function queryRows(
  db: IModelDb,
  ecsql: string,
  outputNames: string[],
): Promise<Array<Record<string, string | null>>> {
  const rows: Array<Record<string, string | null>> = [];
  const reader = db.createQueryReader(ecsql);
  for await (const row of reader) {
    const arr = row.toArray();
    const rec: Record<string, string | null> = {};
    for (let i = 0; i < outputNames.length; i++) {
      const v = arr[i];
      rec[outputNames[i]] = v === null || v === undefined ? null : String(v);
    }
    rows.push(rec);
  }
  return rows;
}

/** Run an ECSql query and return rows as raw positional arrays (untyped). */
export async function queryArrays(
  db: IModelDb,
  ecsql: string,
): Promise<unknown[][]> {
  const out: unknown[][] = [];
  const reader = db.createQueryReader(ecsql);
  for await (const row of reader) out.push(row.toArray());
  return out;
}

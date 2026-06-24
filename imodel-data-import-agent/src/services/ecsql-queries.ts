/*---------------------------------------------------------------------------------------------
 * ECSql query builders — ported from the .NET ECSqlQueryBuilder.cs.
 *
 * In the Node agent we run these directly against the iModel checkpoint with
 * db.createQueryReader(...), instead of going through the platform RPC queryRows that the
 * .NET app used. Querying the iModel's own ECDbMeta is NOT a database access (it is the
 * iModel file) — the agent still holds NO Core/Staging DB connection.
 *
 * Property "kind" values (from ECDbMeta.ECPropertyDef.Kind):
 *   0 = Primitive   1 = Struct   2 = PrimitiveArray   3 = StructArray   4 = Navigation
 *--------------------------------------------------------------------------------------------*/

export const PropertyKind = {
  Primitive: 0,
  Struct: 1,
  PrimitiveArray: 2,
  StructArray: 3,
  Navigation: 4,
} as const;

const POINT_STRUCTS = new Set(["origin", "bboxlow", "bboxhigh"]);
const isPointStruct = (p: string): boolean =>
  POINT_STRUCTS.has(p.toLowerCase());

/** Element-level property kinds for a class (inheritance chain, excludes ExternalSourceAspect). */
export function buildPropertyMetadataQuery(
  schemaName: string,
  className: string,
): string {
  return `SELECT
  p.Name AS PropertyName,
  p.Kind AS PropertyKind,
  p.PrimitiveType AS PrimitiveType
FROM ECDbMeta.ECPropertyDef p
JOIN ECDbMeta.ECClassDef ownerClass ON ownerClass.ECInstanceId = p.Class.Id
JOIN ECDbMeta.ECSchemaDef ownerSchema ON ownerSchema.ECInstanceId = ownerClass.Schema.Id
JOIN ECDbMeta.ECClassDef targetClass ON targetClass.Name = '${className}'
JOIN ECDbMeta.ECSchemaDef targetSchema ON targetSchema.ECInstanceId = targetClass.Schema.Id
  AND (targetSchema.Name = '${schemaName}' OR targetSchema.Alias = '${schemaName}')
JOIN ECDbMeta.ClassHasAllBaseClasses abc ON abc.SourceECInstanceId = targetClass.ECInstanceId
  AND abc.TargetECInstanceId = ownerClass.ECInstanceId
WHERE ownerClass.Name <> 'ExternalSourceAspect'
ORDER BY p.Name`;
}

/** Discover unique + multi aspect classes attached to elements of a class. */
export function buildAspectDiscoveryQuery(
  schemaName: string,
  className: string,
  sampleLimit = 100,
): string {
  return `SELECT DISTINCT
  ec_classname(a.ECClassId, 's') AS AspectSchemaName,
  ec_classname(a.ECClassId, 'c') AS AspectClassName,
  CAST(a.ECClassId AS TEXT) AS AspectClassId
FROM BisCore.ElementOwnsUniqueAspect rel
JOIN BisCore.ElementUniqueAspect a ON a.ECInstanceId = rel.TargetECInstanceId
WHERE rel.SourceECInstanceId IN (
  SELECT e.ECInstanceId FROM [${schemaName}].[${className}] e LIMIT ${sampleLimit}
)
AND ec_classname(a.ECClassId, 'c') <> 'ExternalSourceAspect'

UNION

SELECT DISTINCT
  ec_classname(a.ECClassId, 's') AS AspectSchemaName,
  ec_classname(a.ECClassId, 'c') AS AspectClassName,
  CAST(a.ECClassId AS TEXT) AS AspectClassId
FROM BisCore.ElementOwnsMultiAspects rel
JOIN BisCore.ElementMultiAspect a ON a.ECInstanceId = rel.TargetECInstanceId
WHERE rel.SourceECInstanceId IN (
  SELECT e.ECInstanceId FROM [${schemaName}].[${className}] e LIMIT ${sampleLimit}
)
AND ec_classname(a.ECClassId, 'c') <> 'ExternalSourceAspect'`;
}

/** All properties of an aspect class by its ClassId. */
export function buildAspectPropertyMetadataQueryByClassId(
  aspectClassId: string,
): string {
  return `SELECT
  p.Name AS PropertyName,
  p.DisplayLabel AS DisplayLabel,
  p.PrimitiveType AS PrimitiveType,
  p.Kind AS PropertyKind
FROM ECDbMeta.ECPropertyDef p
WHERE p.Class.Id = ${aspectClassId}
ORDER BY p.Name`;
}

export interface BuiltQuery {
  query: string;
  /** Output column names, in order, that the SELECT produces. */
  outputNames: string[];
}

/** Aspect value query: Element.Id + requested aspect properties. */
export function buildAspectQuery(
  aspectSchema: string,
  aspectClassName: string,
  propertyNames: string[],
  propertyKinds: Map<string, number>,
  limit = 1000,
  elementSchema?: string,
  elementClassName?: string,
): BuiltQuery {
  const selectParts = ["a.Element.Id AS [elementId]"];
  const outputNames = ["elementId"];

  for (const propName of propertyNames) {
    const kind = propertyKinds.has(propName)
      ? propertyKinds.get(propName)!
      : -1;
    if (kind >= 0) {
      if (kind === PropertyKind.Navigation)
        selectParts.push(`a.[${propName}].Id AS [${propName}]`);
      else selectParts.push(`a.[${propName}] AS [${propName}]`);
      outputNames.push(propName);
      continue;
    }

    if (propName.includes("_")) {
      const parts = propName.split("_");
      const suffix = parts[parts.length - 1];
      const fullSuffix = parts.slice(1).join("_");
      if (propertyKinds.has(fullSuffix)) {
        selectParts.push(`a.[${fullSuffix}] AS [${propName}]`);
        outputNames.push(propName);
      } else if (propertyKinds.has(suffix)) {
        selectParts.push(`a.[${suffix}] AS [${propName}]`);
        outputNames.push(propName);
      } else {
        selectParts.push(`a.[${propName}] AS [${propName}]`);
        outputNames.push(propName);
      }
      continue;
    }

    selectParts.push(`a.[${propName}] AS [${propName}]`);
    outputNames.push(propName);
  }

  let whereClause = "";
  if (elementSchema && elementClassName) {
    whereClause = `\nWHERE a.Element.Id IN (SELECT ECInstanceId FROM [${elementSchema}].[${elementClassName}])`;
  }
  const query = `SELECT ${selectParts.join(", ")}\nFROM [${aspectSchema}].[${aspectClassName}] a${whereClause}\nLIMIT ${limit}`;
  return { query, outputNames };
}

/** Element value query for a set of requested properties using discovered kinds. */
export function buildElementQuery(
  schema: string,
  className: string,
  requestedPropertyNames: string[],
  propertyKinds: Map<string, number>,
  limit = 1000,
): BuiltQuery {
  const selectParts = ["e.ECInstanceId AS [ECInstanceId]"];
  const outputNames = ["ECInstanceId"];

  for (const propName of requestedPropertyNames) {
    if (propName.toLowerCase() === "ecinstanceid") continue;
    if (propName.toLowerCase() === "ecclassid") {
      selectParts.push("e.ECClassId AS [ECClassId]");
      outputNames.push("ECClassId");
      continue;
    }

    if (propName.includes("_")) {
      const fullKind = propertyKinds.has(propName)
        ? propertyKinds.get(propName)!
        : -99;
      if (fullKind !== -99) {
        if (fullKind === PropertyKind.Navigation)
          selectParts.push(`e.[${propName}].Id AS [${propName}]`);
        else selectParts.push(`e.[${propName}] AS [${propName}]`);
        outputNames.push(propName);
        continue;
      }
      const parts = propName.split("_");
      const parentName = parts[0];
      const parentKind = propertyKinds.has(parentName)
        ? propertyKinds.get(parentName)!
        : -1;
      if (parentKind === PropertyKind.Struct || parentKind === -1) {
        selectParts.push(`e.${parts.join(".")} AS [${propName}]`);
        outputNames.push(propName);
      }
      continue;
    }

    let kind = propertyKinds.has(propName) ? propertyKinds.get(propName)! : -1;
    if (isPointStruct(propName) && kind !== PropertyKind.Struct)
      kind = PropertyKind.Struct;

    switch (kind) {
      case PropertyKind.Navigation: {
        const nav: Record<string, string> = {
          model: "Model",
          category: "Category",
          parent: "Parent",
          codescope: "CodeScope",
          codespecification: "CodeSpecification",
          typedefinition: "TypeDefinition",
        };
        const mapped = nav[propName.toLowerCase()];
        selectParts.push(`e.${mapped ?? `[${propName}]`}.Id AS [${propName}]`);
        outputNames.push(propName);
        break;
      }
      case PropertyKind.Struct:
        if (isPointStruct(propName)) {
          selectParts.push(`e.${propName}.X AS [${propName}__X]`);
          selectParts.push(`e.${propName}.Y AS [${propName}__Y]`);
          selectParts.push(`e.${propName}.Z AS [${propName}__Z]`);
          outputNames.push(
            `${propName}__X`,
            `${propName}__Y`,
            `${propName}__Z`,
          );
        } else if (propName.toLowerCase() === "placement") {
          selectParts.push("e.Placement.Origin.X AS [Placement__X]");
          selectParts.push("e.Placement.Origin.Y AS [Placement__Y]");
          selectParts.push("e.Placement.Origin.Z AS [Placement__Z]");
          outputNames.push("Placement__X", "Placement__Y", "Placement__Z");
        } else {
          selectParts.push(`e.[${propName}] AS [${propName}]`);
          outputNames.push(propName);
        }
        break;
      case PropertyKind.PrimitiveArray:
      case PropertyKind.StructArray:
        selectParts.push(`e.[${propName}] AS [${propName}]`);
        outputNames.push(propName);
        break;
      default:
        selectParts.push(`e.${propName} AS [${propName}]`);
        outputNames.push(propName);
        break;
    }
  }

  const query = `SELECT ${selectParts.join(", ")}\nFROM [${schema}].[${className}] e\nLIMIT ${limit}`;
  return { query, outputNames };
}

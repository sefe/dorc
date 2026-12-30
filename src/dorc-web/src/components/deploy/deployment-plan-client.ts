import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import type { RequestProperty } from '../../apis/dorc-api';
import type { TreeNode } from './component-tree/TreeNode';

export type DeploymentArtifactMode =
  | 'None'
  | 'Build'
  | 'ModuleVersion'
  | 'OptionalBuild';

export type DeploymentTargetMode =
  | 'ExistingEnvironment'
  | 'NewEphemeralEnvironment';

export interface DeploymentPlanStep {
  ComponentId: number;
  ComponentName: string;
  ComponentType: string;
  TerraformSourceType: string;
  ArtifactMode: DeploymentArtifactMode;
  CatalogTemplateName?: string;
  CatalogTemplateVersion?: string;
}

export interface ProjectStackProfile {
  Id: string;
  Name: string;
  Kind: 'Stack' | 'Bundle' | 'EphemeralPolicy' | string;
  Description?: string;
  ComponentNames: string[];
  RequiresBuildArtifact: boolean;
  EphemeralBlueprintId?: number;
  BaseEnvironmentName?: string;
  DefaultTierName?: string;
  DefaultTtlHours?: number;
}

export interface ProjectDeploymentCatalog {
  ProjectId: number;
  ProjectName: string;
  Steps: DeploymentPlanStep[];
  Profiles: ProjectStackProfile[];
}

export interface DeploymentPlanRequest {
  Project: string;
  TargetMode: DeploymentTargetMode;
  Environment?: string;
  Components?: string[];
  BuildUrl?: string;
  BuildText?: string;
  BuildNum?: string;
  VstsUrl?: string;
  Pinned?: boolean;
  RequestProperties?: RequestProperty[];
  BlueprintId?: number;
  BaseEnvironmentName?: string;
  EnvironmentName?: string;
  TierName?: string;
  TtlHours?: number;
  Purpose?: string;
  Parameters?: Record<string, string>;
}

export interface DeploymentPlanResult {
  TargetMode: DeploymentTargetMode;
  RequestId?: number;
  RequestIds: number[];
  EnvironmentId?: number;
  EnvironmentName?: string;
  Status: string;
  EffectiveArtifactMode: DeploymentArtifactMode;
}

export interface SelectedArtifactAssessment {
  requiresBuildArtifact: boolean;
  allCatalog: boolean;
  anySelected: boolean;
  summaryText: string;
}

export interface ProjectArtifactSupport {
  hasRequiredBuild: boolean;
  hasOptionalBuild: boolean;
  shouldFetchBuildDefinitions: boolean;
  suppressMissingBuildDefinitionsError: boolean;
}

export interface ArtifactSupportNode
  extends Pick<
    TreeNode,
    'artifactMode' | 'componentType' | 'terraformSourceType'
  > {
  children?: ReadonlyArray<ArtifactSupportNode>;
}

function collectLeafNodes(
  nodes: ReadonlyArray<ArtifactSupportNode>,
  leaves: Array<
    Pick<TreeNode, 'artifactMode' | 'componentType' | 'terraformSourceType'>
  >
): void {
  for (const node of nodes) {
    if (node.children && node.children.length > 0) {
      collectLeafNodes(node.children, leaves);
    } else {
      leaves.push(node);
    }
  }
}

export function assessProjectArtifactSupport(
  nodes: ReadonlyArray<ArtifactSupportNode>
): ProjectArtifactSupport {
  const leaves: Array<
    Pick<TreeNode, 'artifactMode' | 'componentType' | 'terraformSourceType'>
  > = [];
  collectLeafNodes(nodes ?? [], leaves);

  let hasRequiredBuild = false;
  let hasOptionalBuild = false;

  for (const leaf of leaves) {
    const mode = resolveNodeArtifactMode(leaf);
    if (mode === 'Build') {
      hasRequiredBuild = true;
    } else if (mode === 'OptionalBuild') {
      hasOptionalBuild = true;
    }
  }

  return {
    hasRequiredBuild,
    hasOptionalBuild,
    shouldFetchBuildDefinitions: hasRequiredBuild || hasOptionalBuild,
    suppressMissingBuildDefinitionsError: !hasRequiredBuild
  };
}

export function shouldShowBuildControls(
  projectSupport: ProjectArtifactSupport,
  selectedAssessment: SelectedArtifactAssessment,
  buildDefinitionsCount: number,
  buildDefsLoading: boolean,
  isFolderProject: boolean
): boolean {
  if (
    selectedAssessment.anySelected &&
    !selectedAssessment.requiresBuildArtifact &&
    selectedAssessment.allCatalog
  ) {
    return false;
  }
  if (!projectSupport.hasRequiredBuild && !projectSupport.hasOptionalBuild) {
    return false;
  }
  if (
    !projectSupport.hasRequiredBuild &&
    !buildDefsLoading &&
    buildDefinitionsCount === 0 &&
    !isFolderProject
  ) {
    return false;
  }
  return true;
}

export function assessSelectedArtifactRequirement(
  nodes: ReadonlyArray<
    Pick<TreeNode, 'artifactMode' | 'componentType' | 'terraformSourceType'>
  >
): SelectedArtifactAssessment {
  if (!nodes || nodes.length === 0) {
    return {
      requiresBuildArtifact: true,
      allCatalog: false,
      anySelected: false,
      summaryText: 'Select one or more components to deploy.'
    };
  }

  let requiresBuildArtifact = false;
  let allCatalog = true;

  for (const node of nodes) {
    const mode = resolveNodeArtifactMode(node);
    if (mode === 'Build') {
      requiresBuildArtifact = true;
    }
    if (mode !== 'ModuleVersion') {
      allCatalog = false;
    }
  }

  if (requiresBuildArtifact) {
    return {
      requiresBuildArtifact: true,
      allCatalog: false,
      anySelected: true,
      summaryText: 'Selected components require a build artifact.'
    };
  }

  if (allCatalog) {
    return {
      requiresBuildArtifact: false,
      allCatalog: true,
      anySelected: true,
      summaryText:
        'Catalog module components selected — no build artifact is required.'
    };
  }

  return {
    requiresBuildArtifact: false,
    allCatalog: false,
    anySelected: true,
    summaryText:
      'Build artifact is optional for the selected components. You can deploy directly or pick a build.'
  };
}

export function resolveNodeArtifactMode(
  node: Pick<TreeNode, 'artifactMode' | 'componentType' | 'terraformSourceType'>
): DeploymentArtifactMode {
  if (node.artifactMode) {
    return node.artifactMode;
  }
  if (node.terraformSourceType === 'Catalog') {
    return 'ModuleVersion';
  }
  if (node.componentType === 'Terraform') {
    return 'Build';
  }
  return 'OptionalBuild';
}

function buildApiUrl(path: string): string {
  const base = (dorcApiConfiguration.basePath ?? '').replace(/\/+$/, '');
  return `${base}${path}`;
}

function buildApiHeaders(): Record<string, string> {
  const headers: Record<string, string> = {
    'Content-Type': 'application/json'
  };
  const token = dorcApiConfiguration.accessToken?.('');
  if (token) {
    headers.Authorization = /^Bearer\s+/i.test(token)
      ? token
      : `Bearer ${token}`;
  }
  return headers;
}

export async function fetchProjectDeploymentCatalog(
  projectId: number
): Promise<ProjectDeploymentCatalog> {
  const response = await fetch(
    buildApiUrl(`/DeploymentPlans/project/${projectId}/profiles`),
    {
      method: 'GET',
      credentials: 'include',
      headers: buildApiHeaders()
    }
  );
  if (!response.ok) {
    const text = await response.text();
    throw new Error(text || `Failed to load project deployment catalog (${response.status})`);
  }
  return (await response.json()) as ProjectDeploymentCatalog;
}

export async function executeDeploymentPlan(
  request: DeploymentPlanRequest
): Promise<DeploymentPlanResult> {
  const response = await fetch(buildApiUrl('/DeploymentPlans'), {
    method: 'POST',
    credentials: 'include',
    headers: buildApiHeaders(),
    body: JSON.stringify(request)
  });
  if (!response.ok) {
    const text = await response.text();
    throw new Error(text || `Failed to execute deployment plan (${response.status})`);
  }
  return (await response.json()) as DeploymentPlanResult;
}

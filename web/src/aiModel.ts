export type AiModelOption = {
  id: string;
  label: string;
  description: string;
};

export type AiStatus = {
  configured: boolean;
  defaultModel: string;
  allowedModels: AiModelOption[];
  executionPolicy: string;
};

export type AiSessionSummary = {
  id: string;
  title: string;
  model: string;
  autoApproveDiagnostics: boolean;
  hasPendingActions: boolean;
  pendingActionCount: number;
  messageCount: number;
  createdAt: string;
  updatedAt: string;
};

export type AiMessage = {
  id: string;
  sessionId: string;
  role: 'user' | 'assistant' | 'tool' | 'system';
  content: string;
  meta?: Record<string, unknown>;
  createdAt: string;
};

export type AiTargetEndpoint = {
  id: string;
  displayName: string;
  hostname: string;
  online: boolean;
  revoked?: boolean;
};

export type AiActionJobRef = {
  id: string;
  endpointId: string;
  endpointName?: string;
  kind: string;
  status: string;
};

export type AiAction = {
  id: string;
  sessionId: string;
  interactionId: string;
  callId: string;
  toolName: string;
  arguments: Record<string, unknown>;
  summary: string;
  riskLevel: 'low' | 'medium' | 'high';
  targetEndpointIds: string[];
  targetEndpoints: AiTargetEndpoint[];
  status: 'pending' | 'executed' | 'rejected' | 'failed';
  decisionBy: string | null;
  decisionNote: string | null;
  result: Record<string, unknown> | null;
  createdAt: string;
  resolvedAt: string | null;
};

export type AiSessionDetail = {
  session: AiSessionSummary;
  messages: AiMessage[];
  actions: AiAction[];
  pendingActions: AiAction[];
};

const TOOL_LABELS: Record<string, string> = {
  get_fleet_overview: 'Fleet overview',
  list_endpoints: 'List endpoints',
  get_endpoint_details: 'Endpoint details',
  list_groups: 'List groups',
  list_scripts: 'Script library',
  list_jobs: 'Recent jobs',
  get_job_output: 'Job output',
  run_powershell: 'Run PowerShell',
  run_saved_script: 'Run saved script',
  refresh_inventory: 'Refresh inventory',
  explore_storage: 'Explore storage',
  manage_files: 'File operation',
  reboot_endpoints: 'Reboot endpoints',
  update_agents: 'Update RMM agents',
  cancel_job: 'Cancel queued job',
  move_endpoints_to_group: 'Move to group',
};

export function toolLabel(toolName: string): string {
  return TOOL_LABELS[toolName] || toolName.replaceAll('_', ' ');
}

export function riskLabel(risk: AiAction['riskLevel']): string {
  if (risk === 'high') return 'High impact';
  if (risk === 'medium') return 'Medium impact';
  return 'Low impact';
}

export function actionStatusLabel(status: AiAction['status']): string {
  if (status === 'pending') return 'Awaiting approval';
  if (status === 'executed') return 'Executed';
  if (status === 'rejected') return 'Declined';
  return 'Failed';
}

export function extractActionJobs(action: AiAction): AiActionJobRef[] {
  const result = action.result;
  if (!result || typeof result !== 'object') return [];
  const list: AiActionJobRef[] = [];
  if (Array.isArray(result.jobs)) {
    for (const item of result.jobs) {
      if (item && typeof item === 'object' && typeof (item as Record<string, unknown>).id === 'string') {
        const rec = item as Record<string, unknown>;
        list.push({
          id: String(rec.id),
          endpointId: String(rec.endpointId || ''),
          endpointName: typeof rec.endpointName === 'string' ? rec.endpointName : undefined,
          kind: String(rec.kind || 'job'),
          status: String(rec.status || 'queued'),
        });
      }
    }
  } else if (result.job && typeof result.job === 'object' && typeof (result.job as Record<string, unknown>).id === 'string') {
    const rec = result.job as Record<string, unknown>;
    list.push({
      id: String(rec.id),
      endpointId: String(rec.endpointId || ''),
      endpointName: typeof rec.endpointName === 'string' ? rec.endpointName : undefined,
      kind: String(rec.kind || 'job'),
      status: String(rec.status || 'cancelled'),
    });
  }
  return list;
}

export function actionCodePreview(action: AiAction): { label: string; text: string } | null {
  const args = action.arguments || {};
  if ((action.toolName === 'run_powershell' || action.toolName === 'run_saved_script') && typeof args.script === 'string') {
    return {
      label: action.toolName === 'run_saved_script' && typeof args.scriptName === 'string'
        ? `PowerShell · ${args.scriptName}`
        : 'Windows PowerShell (LocalSystem)',
      text: args.script,
    };
  }
  if (action.toolName === 'manage_files') {
    const details = { ...args };
    delete details.endpointId;
    delete details.reason;
    return { label: `Files · ${String(args.action || 'operation')}`, text: JSON.stringify(details, null, 2) };
  }
  if (action.toolName === 'explore_storage' && typeof args.path === 'string') {
    return { label: 'Storage scan path', text: args.path };
  }
  if (action.toolName === 'reboot_endpoints') {
    return {
      label: 'Reboot schedule',
      text: `Delay: ${String(args.delaySeconds ?? 30)}s\nReason: ${String(args.reason || 'Library IT maintenance')}`,
    };
  }
  if (action.toolName === 'move_endpoints_to_group') {
    return { label: 'Target group', text: String(args.groupName || args.groupId || '') };
  }
  if (action.toolName === 'cancel_job' && typeof args.jobId === 'string') {
    return { label: 'Job ID', text: args.jobId };
  }
  return null;
}

export type PromptBlock =
  | { kind: 'text'; text: string }
  | { kind: 'code'; lang: string; text: string };

/** Splits assistant markdown into plain text and fenced code blocks without HTML injection. */
export function parseMessageBlocks(content: string): PromptBlock[] {
  const blocks: PromptBlock[] = [];
  const regex = /```([a-zA-Z0-9_-]*)\r?\n([\s\S]*?)```/g;
  let cursor = 0;
  let match: RegExpExecArray | null;
  while ((match = regex.exec(content)) !== null) {
    if (match.index > cursor) {
      const before = content.slice(cursor, match.index).trim();
      if (before) blocks.push({ kind: 'text', text: before });
    }
    blocks.push({ kind: 'code', lang: match[1] || 'text', text: match[2].replace(/\r?\n$/, '') });
    cursor = match.index + match[0].length;
  }
  if (cursor < content.length) {
    const tail = content.slice(cursor).trim();
    if (tail) blocks.push({ kind: 'text', text: tail });
  }
  return blocks.length ? blocks : [{ kind: 'text', text: content }];
}

export const STARTER_PROMPTS: ReadonlyArray<{ title: string; prompt: string }> = [
  {
    title: 'Fleet health triage',
    prompt: 'Check the fleet overview and list any endpoints with low disk space (<15% free), pending reboots, or offline status.',
  },
  {
    title: 'Investigate failed jobs',
    prompt: 'Review recent failed jobs, inspect their output, and explain what went wrong and how to remediate it.',
  },
  {
    title: 'Check Windows services',
    prompt: 'Check the Print Spooler and Windows Update service status across our online endpoints.',
  },
  {
    title: 'Refresh fleet inventory',
    prompt: 'Queue an inventory refresh on all currently online endpoints.',
  },
];

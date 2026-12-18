import { Component, Input } from '@angular/core';

/**
 * What the evidence list needs to know about a part. Structural, so both a plan part and the
 * settings panel's re-detected build profile (plan item 1.38) satisfy it without being converted.
 */
export interface EvidenceSubject {
  role?: string | null;
  framework?: string | null;
  rootDirectory?: string | null;
  outputDirectory?: string | null;
  evidence?: Record<string, string[]> | null;
}

/** One line of the evidence list: a field, what was chosen for it, and the files that said so. */
export interface EvidenceRow {
  key: string;
  label: string;
  value: string | null;
  /** The files the value was read from; empty means detection could not tell. */
  files: string[];
}

/**
 * Why each field of a plan part was chosen: "Framework Angular — because angular.json".
 *
 * The plan review used to state its answers and never its reasons, so a wrong guess looked exactly
 * as authoritative as a right one and the user had nothing to check it against. A field with no
 * evidence says "could not tell" rather than borrowing the confidence of its neighbours. A part with
 * no evidence at all (a folder the user picked instead) renders nothing: inventing reasons
 * for a plan that was not built from any would be worse than showing none.
 */
@Component({
  selector: 'app-detection-evidence',
  standalone: true,
  templateUrl: './detection-evidence.component.html',
  styleUrl: './detection-evidence.component.scss'
})
export class DetectionEvidenceComponent {
  @Input({ required: true }) part!: EvidenceSubject;

  rows(): EvidenceRow[] {
    const evidence = this.part?.evidence;
    if (!evidence) {
      return [];
    }

    const files = (key: string): string[] => evidence[key] ?? [];
    const rows: EvidenceRow[] = [
      { key: 'framework', label: 'Built with', value: formatFramework(this.part.framework), files: files('framework') },
      { key: 'buildContext', label: 'Folder', value: folderLabel(this.part.rootDirectory), files: files('buildContext') }
    ];
    // Output belongs to a site and a port to a server; asking either of the other would read as a
    // gap ("could not tell") about something that part never has.
    if (this.part.role === 'website') {
      rows.push({ key: 'outputDirectory', label: 'Finished site', value: this.part.outputDirectory ?? null, files: files('outputDirectory') });
    }
    if (this.part.role === 'server') {
      rows.push({ key: 'port', label: 'Port', value: null, files: files('port') });
    }
    return rows;
  }
}

function folderLabel(path: string | null | undefined): string | null {
  if (path === null || path === undefined) {
    return null;
  }
  return path === '' ? 'the main folder' : path;
}

function formatFramework(framework: string | null | undefined): string | null {
  if (!framework) {
    return null;
  }
  switch (framework.toLowerCase()) {
    case 'angular':
      return 'Angular';
    case 'react':
      return 'React';
    case 'vue':
      return 'Vue.js';
    case 'nextjs':
    case 'next':
    case 'next.js':
      return 'Next.js';
    case 'nuxt':
      return 'Nuxt';
    case 'vite':
      return 'Vite';
    case 'dotnet':
    case '.net':
      return '.NET';
    case 'node':
      return 'Node.js';
    default:
      return framework.charAt(0).toUpperCase() + framework.slice(1);
  }
}

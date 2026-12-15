import { Component, EventEmitter, Input, Output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import {
  DeploymentPlan,
  DeploymentPlanKind,
  DeploymentPlanPart,
  DeploymentReadinessResult,
  MissingDeploymentFile,
  ProviderName
} from '../../core/models/api.models';
import { isCoolifyProvider } from '../../core/utils/provider-branding';
import { hasSetupRequirements } from '../../core/utils/readiness-scorecard';
import { ButtonComponent } from '../ui/button/button.component';
import { IconComponent } from '../ui/icon/icon.component';

interface BuildConfigRow {
  label: string;
  value: string;
}

@Component({
  selector: 'app-deploy-plan',
  standalone: true,
  imports: [FormsModule, ButtonComponent, IconComponent],
  templateUrl: './deploy-plan.component.html',
  styleUrl: './deploy-plan.component.scss'
})
export class DeployPlanComponent {
  @Input() loading = false;
  @Input() plan: DeploymentPlan | null = null;
  @Input() activeParts: DeploymentPlanPart[] = [];
  @Input() showManualOverride = false;
  @Input() deploying = false;
  @Input() missingConnections: string[] = [];
  /** Projects on the target server. Only surfaced when there is a genuine choice to make. */
  @Input() destinations: { id: string; name: string }[] = [];
  @Input() selectedDestinationId = '';
  /**
   * The destination id that means "create a new one". When it is the selected destination the
   * card asks for the name; without this the recommended path offered the option and then
   * submitted with no name, which the provider rightly refuses.
   */
  @Input() newDestinationId = '';
  @Input() newDestinationName = '';
  /** GitHub Apps configured in Coolify — needed to grant it access to a private repo. */
  @Input() githubApps: { id: string; name: string }[] = [];
  @Input() selectedGithubAppId = '';
  /** True when the target repo is private and Coolify therefore needs a GitHub App picked. */
  @Input() requireGithubApp = false;
  /**
   * What the repository still needs before this plan can be published.
   *
   * The card had no readiness input at all, so the primary path a new app takes was the one path
   * that never checked. Mirqab's scan came back with three blocking findings — no compose file
   * Coolify could use, no nginx.conf — and the card offered "Yes, deploy it" anyway.
   */
  @Input() readiness: DeploymentReadinessResult | null = null;

  /**
   * Whether DeployAI writes the files this shape needs, rather than leaving them to the user.
   *
   * Both scaffolded shapes do. The card used to tell everyone to "use Manual override to set up
   * these files, then come back" — a screen that reconfigures which parts get deployed and never
   * writes a file, for files DeployAI generates itself.
   */
  @Input() canSetUpFiles = false;

  /** Blocking findings only: a recommended doc must not read as the reason a deploy is refused. */
  private missingBlockingFiles(): MissingDeploymentFile[] {
    return hasSetupRequirements(this.readiness) && !this.readiness.isReady
      ? this.readiness.missingFiles.filter(file => file.severity === 'blocking')
      : [];
  }

  /**
   * What stops the deploy button. Files DeployAt writes itself do not (plan item 4.22): Publish adds
   * them after one approval and merges its own pull request (4.21), and refuses with a plain message
   * if one turns out to have no template.
   */
  blockingFindings(): MissingDeploymentFile[] {
    return this.canSetUpFiles ? [] : this.missingBlockingFiles();
  }

  /** The files Publish will add, named on the card so the approval it asks for is no surprise. */
  filesDeployAtAdds(): MissingDeploymentFile[] {
    return this.canSetUpFiles ? this.missingBlockingFiles() : [];
  }

  /**
   * Where the app runs: DeployAt's servers or a Coolify the user connected. With both connected the card
   * used whichever came first and never said which (2026-12-15), so a choice of more than one is shown.
   */
  @Input() connections: { id: string; name: string }[] = [];
  @Input() selectedConnectionId = '';
  @Output() connectionChange = new EventEmitter<string>();

  /** The Coolify servers an app could run on. A choice is only asked for when there are two or more. */
  @Input() servers: { id: string; name: string }[] = [];
  @Input() selectedServerId = '';

  /** Whether the card is still waiting for the user to say which machine. */
  needsServerChoice(): boolean {
    return this.servers.length > 1 && !this.selectedServerId;
  }

  /**
   * A low-confidence plan whose only open points are questions the host asks on this card (plan item
   * 1.36). Reviewed like a confident one rather than dropped into the manual screen, which never said
   * what detection had been unsure of.
   */
  @Input() reviewable = false;

  /** Set by the host while one of its questions is unanswered: deploying would pick for the user. */
  @Input() acceptBlocked = false;

  showsPlan(): boolean {
    return this.plan?.confidence === 'high' || (this.reviewable && !!this.plan);
  }

  canAccept(): boolean {
    return !this.deploying &&
      !this.acceptBlocked &&
      this.activeParts.length > 0 &&
      this.blockingFindings().length === 0 &&
      !this.needsServerChoice();
  }

  @Output() serverChange = new EventEmitter<string>();

  @Output() destinationChange = new EventEmitter<string>();
  @Output() newDestinationNameChange = new EventEmitter<string>();

  isCreatingDestination(): boolean {
    return !!this.newDestinationId && this.selectedDestinationId === this.newDestinationId;
  }

  /**
   * Plan item 4.23: the project list holds every live app's project, the one choice that can put a
   * new app next to something running, so it stays closed until the user asks for it. An unchosen
   * project is still asked outright (4.15) -- the summary would have nothing to name.
   */
  readonly changingDestination = signal(false);

  /** Whether the user reopened a server or GitHub App DeployAt had already settled (plan item 4.24). */
  readonly changingServer = signal(false);
  readonly changingGithubApp = signal(false);

  nameOf(resources: { id: string; name: string }[], id: string): string {
    return resources.find(resource => resource.id === id)?.name ?? id;
  }

  showsDestinationChoice(): boolean {
    return this.changingDestination() || !this.selectedDestinationId;
  }

  /** The chosen project in words, e.g. "New Coolify project: applyat". */
  destinationSummary(): string {
    if (this.isCreatingDestination()) {
      return `New Coolify project: ${this.newDestinationName.trim()}`;
    }
    const chosen = this.destinations.find(destination => destination.id === this.selectedDestinationId);
    return `Coolify project: ${chosen?.name ?? this.selectedDestinationId}`;
  }
  @Output() githubAppChange = new EventEmitter<string>();
  @Output() accept = new EventEmitter<void>();
  @Output() override = new EventEmitter<void>();
  @Output() selectOption = new EventEmitter<string>();
  @Output() connectProviders = new EventEmitter<void>();
  @Output() back = new EventEmitter<void>();

  roleLabel(role: string): string {
    switch (role) {
      case 'website':
        return 'Your site';
      case 'server':
        return 'Your API';
      case 'database':
        return 'Your database';
      default:
        return role;
    }
  }

  roleDescription(role: string): string {
    if (this.isSingleOriginComposePlan()) {
      // Under compose these are services inside one deployment, not separately-addressed apps —
      // calling the site a "Static site on Coolify" implies a second URL that doesn't exist.
      switch (role) {
        case 'website':
          return 'Web service — serves the site and proxies /api';
        case 'server':
          return 'API service — reached through the site, not its own domain';
        case 'database':
          return 'PostgreSQL on Coolify';
        default:
          return '';
      }
    }

    switch (role) {
      case 'website':
        if (!this.isCoolifyFullStackPlan()) {
          return 'Fast global hosting';
        }
        // A Next.js/Nuxt/etc. app runs a Node server on Coolify, not a static bundle.
        return this.isServerRenderedWebsite() ? 'Web app on Coolify' : 'Static site on Coolify';
      case 'server':
        return this.isCoolifyFullStackPlan() ? 'API on Coolify' : 'Always-on server';
      case 'database':
        return this.isCoolifyFullStackPlan() ? 'PostgreSQL on Coolify' : 'Managed database';
      default:
        return '';
    }
  }

  private isServerRenderedWebsite(): boolean {
    const website = this.plan?.parts.find(part => part.role === 'website');
    const framework = website?.framework?.trim().toLowerCase();
    return framework === 'next' || framework === 'nextjs' || framework === 'nuxt'
      || framework === 'sveltekit' || framework === 'remix';
  }

  isSingleOriginComposePlan(): boolean {
    return this.plan?.planKind === DeploymentPlanKind.CoolifyCompose;
  }

  isCoolifyFullStackPlan(): boolean {
    return this.plan?.planKind === DeploymentPlanKind.CoolifyFullStack ||
      this.isSingleOriginComposePlan() ||
      (this.activeParts.some(part => part.role === 'website' && isCoolifyProvider(part.providerName)) &&
        this.activeParts.some(part => part.role === 'server' && isCoolifyProvider(part.providerName)));
  }

  hasCoolifyPart(): boolean {
    return this.activeParts.some(part => isCoolifyProvider(part.providerName));
  }

  destinationProviderLabel(part: DeploymentPlanPart): string {
    if (isCoolifyProvider(part.providerName)) {
      return 'Coolify';
    }
    if (part.providerName === ProviderName.Vercel) {
      return 'Vercel';
    }
    if (part.providerName === ProviderName.Railway) {
      return 'Railway';
    }
    return part.providerName;
  }

  planTitle(): string {
    if (this.isSingleOriginComposePlan()) {
      return 'Single-origin Coolify setup';
    }
    return this.isCoolifyFullStackPlan() ? 'Coolify full-stack setup' : 'AI Recommended Setup';
  }

  planSubtitle(): string {
    if (this.isSingleOriginComposePlan()) {
      return 'One Docker Compose deployment on your Coolify server, served from a single domain';
    }
    return this.isCoolifyFullStackPlan()
      ? 'Website, API, and database on your Coolify server'
      : 'Based on source code analysis';
  }

  websitePart(): DeploymentPlanPart | undefined {
    return this.activeParts.find(part => part.role === 'website');
  }

  serverPart(): DeploymentPlanPart | undefined {
    return this.activeParts.find(part => part.role === 'server');
  }

  detectedFramework(): string {
    const website = this.websitePart();
    const server = this.serverPart();

    if (website?.framework && server?.framework && website.framework !== server.framework) {
      return `${this.formatFramework(website.framework)} + ${this.formatFramework(server.framework)}`;
    }

    const framework = website?.framework ?? server?.framework;
    return framework ? this.formatFramework(framework) : 'Detected from repository';
  }

  runtimeEnvironment(): string {
    const server = this.serverPart();
    if (server?.dockerfilePath) {
      return 'Docker container';
    }

    if (server?.framework) {
      return `${this.formatFramework(server.framework)} runtime`;
    }

    return 'Node.js 20.x';
  }

  buildConfigRows(): BuildConfigRow[] {
    const part = this.websitePart() ?? this.serverPart();
    if (!part) {
      return [];
    }

    const rows: BuildConfigRow[] = [];
    if (part.buildCommand) {
      rows.push({ label: 'Build Command:', value: part.buildCommand });
    }
    if (part.startCommand) {
      rows.push({ label: 'Start Command:', value: part.startCommand });
    }
    if (part.outputDirectory) {
      rows.push({ label: 'Output Dir:', value: part.outputDirectory });
    }
    if (part.installCommand) {
      rows.push({ label: 'Install Cmd:', value: part.installCommand });
    }

    return rows;
  }

  private formatFramework(framework: string): string {
    const normalized = framework.toLowerCase();
    switch (normalized) {
      case 'nextjs':
      case 'next.js':
        return 'Next.js (React)';
      case 'react':
        return 'React';
      case 'angular':
        return 'Angular';
      case 'vue':
        return 'Vue.js';
      case 'nuxt':
        return 'Nuxt.js';
      case 'dotnet':
      case '.net':
        return '.NET';
      default:
        return framework;
    }
  }
}

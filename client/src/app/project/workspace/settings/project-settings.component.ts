import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ProjectConfigPanelComponent } from './project-config-panel.component';
import { ProjectServicesPanelComponent } from './project-services-panel.component';
import { ProjectAppServicesPanelComponent } from './project-app-services-panel/project-app-services-panel.component';
import { ProjectRemovalsPanelComponent } from './project-removals-panel/project-removals-panel.component';
import { ProjectDatastoresPanelComponent } from './project-datastores-panel/project-datastores-panel.component';
import { ProjectDeletePanelComponent } from './project-delete-panel/project-delete-panel.component';
import { ProjectValuesPanelComponent } from './project-values-panel/project-values-panel.component';
import { ProjectVolumesPanelComponent } from './project-volumes-panel/project-volumes-panel.component';
import { ProjectEnvironmentsPanelComponent } from './project-environments-panel/project-environments-panel.component';

@Component({
  selector: 'app-project-settings',
  standalone: true,
  imports: [
    RouterLink,
    ProjectConfigPanelComponent,
    ProjectEnvironmentsPanelComponent,
    ProjectAppServicesPanelComponent,
    ProjectRemovalsPanelComponent,
    ProjectDatastoresPanelComponent,
    ProjectDeletePanelComponent,
    ProjectValuesPanelComponent,
    ProjectVolumesPanelComponent,
    ProjectServicesPanelComponent
  ],
  templateUrl: './project-settings.component.html',
  styleUrl: './project-settings.component.scss'
})
export class ProjectSettingsComponent {
  /** The page is long, and each of these is what somebody comes here for. */
  readonly places = [
    { id: 'values', label: 'Settings and secrets' },
    { id: 'basics', label: 'Name and publishing' },
    { id: 'parts', label: 'Parts and databases' },
    { id: 'files', label: 'Files it keeps' },
    { id: 'delete', label: 'Delete the app' }
  ];

  jump(id: string): void {
    document.getElementById(id)?.scrollIntoView({ block: 'start' });
  }
}

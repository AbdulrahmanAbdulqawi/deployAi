import { Component } from '@angular/core';
import { ProjectConfigPanelComponent } from './project-config-panel.component';
import { ProjectServicesPanelComponent } from './project-services-panel.component';
import { ProjectAppServicesPanelComponent } from './project-app-services-panel/project-app-services-panel.component';
import { ProjectRemovalsPanelComponent } from './project-removals-panel/project-removals-panel.component';
import { ProjectDatastoresPanelComponent } from './project-datastores-panel/project-datastores-panel.component';
import { ProjectVolumesPanelComponent } from './project-volumes-panel/project-volumes-panel.component';
import { ProjectEnvironmentsPanelComponent } from './project-environments-panel/project-environments-panel.component';

@Component({
  selector: 'app-project-settings',
  standalone: true,
  imports: [
    ProjectConfigPanelComponent,
    ProjectEnvironmentsPanelComponent,
    ProjectAppServicesPanelComponent,
    ProjectRemovalsPanelComponent,
    ProjectDatastoresPanelComponent,
    ProjectVolumesPanelComponent,
    ProjectServicesPanelComponent
  ],
  templateUrl: './project-settings.component.html',
  styleUrl: './project-settings.component.scss'
})
export class ProjectSettingsComponent {}

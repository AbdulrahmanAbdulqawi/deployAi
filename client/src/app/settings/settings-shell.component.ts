import { Component } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { TabBarComponent, TabBarItem } from '../shared/ui/tab-bar/tab-bar.component';

@Component({
  selector: 'app-settings-shell',
  standalone: true,
  imports: [RouterOutlet, TabBarComponent],
  templateUrl: './settings-shell.component.html',
  styleUrl: './settings-shell.component.scss'
})
export class SettingsShellComponent {
  readonly tabs: TabBarItem[] = [
    { label: 'Connections', path: 'connections' },
    { label: 'Notifications', path: 'notifications' },
    { label: 'Account', path: 'account' }
  ];
}

import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { Setting } from '../models/setting.model';
import { NgClass, KeyValuePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Nl2BrPipe } from '../nl2br.pipe';
import { FileSizePipe } from '../filesize.pipe';
import { SettingsService } from '../settings.service';
import { CdkDrag, CdkDragDrop, CdkDragHandle, CdkDropList, moveItemInArray } from '@angular/cdk/drag-drop';

interface ProviderRow {
  provider: number;
  apiKey: string;
  showKey: boolean;
}

// Where to find the API key for each provider, keyed by the Provider enum name.
const API_KEY_HELP: { [name: string]: { url: string; text: string } } = {
  RealDebrid: { url: 'https://real-debrid.com/apitoken', text: 'real-debrid.com/apitoken' },
  AllDebrid: { url: 'https://alldebrid.com/apikeys/', text: 'alldebrid.com/apikeys' },
  Premiumize: { url: 'https://www.premiumize.me/account/', text: 'premiumize.me/account' },
  TorBox: { url: 'https://torbox.app/settings/', text: 'torbox.app/settings' },
  DebridLink: { url: 'https://debrid-link.com/webapp/apikey', text: 'debrid-link.com/webapp/apikey' },
  HIGHWAY: { url: 'https://high-way.me/', text: 'high-way.me (Sitzungen > API-Token erstellen)' },
};

@Component({
  selector: 'app-settings',
  templateUrl: './settings.component.html',
  styleUrls: ['./settings.component.scss'],
  imports: [NgClass, FormsModule, KeyValuePipe, Nl2BrPipe, FileSizePipe, CdkDropList, CdkDrag, CdkDragHandle],
  changeDetection: ChangeDetectionStrategy.Eager,
  standalone: true,
})
export class SettingsComponent implements OnInit {
  private settingsService = inject(SettingsService);

  public activeTab = 0;

  public tabs: Setting[] = [];

  public saving = false;
  public error: string;

  public testPathError: string;
  public testPathSuccess: boolean;

  public testDownloadSpeedError: string;
  public testDownloadSpeedSuccess: number;

  public testWriteSpeedError: string;
  public testWriteSpeedSuccess: number;

  public testAria2cConnectionError: string = null;
  public testAria2cConnectionSuccess: string = null;

  public canRegisterMagnetHandler = false;

  // The providers in priority order. The first one is stored as the primary provider (Provider:Provider and
  // Provider:ApiKey), the others as Provider:Additional:<name> with their position as priority.
  public providerRows: ProviderRow[] = [];
  public providerNames: { [value: number]: string } = {};

  ngOnInit(): void {
    this.reset();
    this.canRegisterMagnetHandler = !!(window.isSecureContext && 'registerProtocolHandler' in navigator);
  }

  public reset(): void {
    this.settingsService.get().subscribe((settings) => {
      this.tabs = settings.filter((m) => m.key.indexOf(':') === -1);

      for (let tab of this.tabs) {
        tab.settings = settings.filter((m) => m.key.indexOf(`${tab.key}:`) > -1);
      }

      this.loadProviders();
      this.rememberSavedValues();
    });
  }

  private findSetting(key: string): Setting {
    return this.tabs.flatMap((m) => m.settings).find((m) => m.key === key);
  }

  private loadProviders(): void {
    const primary = this.findSetting('Provider:Provider');
    const primaryKey = this.findSetting('Provider:ApiKey');

    this.providerNames = {};

    for (const [value, name] of Object.entries(primary.enumValues)) {
      this.providerNames[Number(value)] = name;
    }

    const additional = Object.keys(this.providerNames)
      .map(Number)
      .filter((value) => value !== Number(primary.value))
      .map((value) => ({
        provider: value,
        apiKey: (this.findSetting(`Provider:Additional:${this.providerNames[value]}:ApiKey`)?.value as string) ?? '',
        priority: Number(this.findSetting(`Provider:Additional:${this.providerNames[value]}:Priority`)?.value ?? 0),
      }))
      .filter((m) => m.priority > 0 && m.apiKey)
      .sort((a, b) => a.priority - b.priority);

    this.providerRows = [];

    if (primaryKey.value || additional.length === 0) {
      this.providerRows.push({
        provider: Number(primary.value),
        apiKey: (primaryKey.value as string) ?? '',
        showKey: false,
      });
    }

    for (const row of additional) {
      this.providerRows.push({ provider: row.provider, apiKey: row.apiKey, showKey: false });
    }
  }

  // Copies the list back into the settings so ok() saves it like any other change.
  private storeProviders(): string | null {
    const missingKey = this.providerRows.find((m) => !m.apiKey?.trim());

    if (missingKey) {
      return `Enter an API key for ${this.providerNames[missingKey.provider]}, or remove it from the list.`;
    }

    const [primary, ...others] = this.providerRows;

    const oldPrimary = Number(this.findSetting('Provider:Provider').value);
    const oldPrimaryKey = (this.findSetting('Provider:ApiKey').value as string) ?? '';

    this.findSetting('Provider:Provider').value = primary.provider;
    this.findSetting('Provider:ApiKey').value = primary.apiKey.trim();

    for (const value of Object.keys(this.providerNames).map(Number)) {
      const name = this.providerNames[value];
      const index = others.findIndex((m) => m.provider === value);
      const apiKey = this.findSetting(`Provider:Additional:${name}:ApiKey`);

      if (index !== -1) {
        apiKey.value = others[index].apiKey.trim();
      } else if (value === oldPrimary && value !== primary.provider && oldPrimaryKey) {
        // A provider taken off the list keeps its key with priority 0, so torrents still on it can finish.
        apiKey.value = oldPrimaryKey;
      }

      this.findSetting(`Provider:Additional:${name}:Priority`).value = index === -1 ? 0 : index + 1;
    }

    return null;
  }

  public get unusedProviders(): number[] {
    return Object.keys(this.providerNames)
      .map(Number)
      .filter((value) => !this.providerRows.some((m) => m.provider === value));
  }

  // The providers a row can switch to: its own and the ones not in the list yet.
  public providerOptions(row: ProviderRow): number[] {
    return [row.provider, ...this.unusedProviders].sort((a, b) => a - b);
  }

  public apiKeyHelp(provider: number): { url: string; text: string } {
    return API_KEY_HELP[this.providerNames[provider]];
  }

  public addProvider(): void {
    const next = this.unusedProviders[0];

    if (next === undefined) {
      return;
    }

    this.providerRows.push({ provider: next, apiKey: '', showKey: true });
  }

  public removeProvider(index: number): void {
    if (this.providerRows.length <= 1) {
      return;
    }

    this.providerRows.splice(index, 1);
  }

  public moveProvider(index: number, offset: number): void {
    moveItemInArray(this.providerRows, index, index + offset);
  }

  public dropProvider(event: CdkDragDrop<ProviderRow[]>): void {
    moveItemInArray(this.providerRows, event.previousIndex, event.currentIndex);
  }

  // The provider list replaces these settings. Failover is only shown once there is more than one provider.
  public isSettingVisible(setting: Setting): boolean {
    if (
      setting.key === 'Provider:Provider' ||
      setting.key === 'Provider:ApiKey' ||
      setting.key.startsWith('Provider:Additional')
    ) {
      return false;
    }

    if (setting.key.startsWith('Provider:Failover')) {
      return this.providerRows.length > 1;
    }

    return true;
  }

  // Values as last loaded or saved. Only settings changed on this page are sent, so a save cannot undo a
  // setting changed elsewhere since the page was opened (the navbar pause button or speed slider).
  private savedValues = new Map<string, unknown>();

  private rememberSavedValues(): void {
    this.savedValues = new Map(this.tabs.flatMap((m) => m.settings).map((m) => [m.key, m.value] as [string, unknown]));
  }

  public ok(): void {
    this.error = this.storeProviders();

    if (this.error) {
      return;
    }

    this.saving = true;

    const settingsToSave = this.tabs
      .flatMap((m) => m.settings)
      .filter((m) => m.type !== 'Object')
      .filter((m) => !this.savedValues.has(m.key) || this.savedValues.get(m.key) !== m.value);

    this.settingsService.update(settingsToSave).subscribe({
      next: () => {
        this.rememberSavedValues();
        setTimeout(() => {
          this.saving = false;
        }, 1000);
      },
      error: (err) => {
        this.saving = false;
        this.error = typeof err.error === 'string' ? err.error : (err.message ?? 'Unable to save settings.');
      },
    });
  }

  public testDownloadPath(): void {
    const settingDownloadPath = this.tabs
      .find((m) => m.key === 'DownloadClient')
      .settings.find((m) => m.key === 'DownloadClient:DownloadPath').value as string;

    this.saving = true;
    this.testPathError = null;
    this.testPathSuccess = false;

    this.settingsService.testPath(settingDownloadPath).subscribe({
      next: () => {
        this.saving = false;
        this.testPathSuccess = true;
      },
      error: (err) => {
        this.testPathError = err.error;
        this.saving = false;
      },
    });
  }

  public testDownloadSpeed(): void {
    this.saving = true;
    this.testDownloadSpeedError = null;
    this.testDownloadSpeedSuccess = 0;

    this.settingsService.testDownloadSpeed().subscribe({
      next: (result) => {
        this.saving = false;
        this.testDownloadSpeedSuccess = result;
      },
      error: (err) => {
        this.testDownloadSpeedError = err.error;
        this.saving = false;
      },
    });
  }
  public testWriteSpeed(): void {
    this.saving = true;
    this.testWriteSpeedError = null;
    this.testWriteSpeedSuccess = 0;

    this.settingsService.testWriteSpeed().subscribe({
      next: (result) => {
        this.saving = false;
        this.testWriteSpeedSuccess = result;
      },
      error: (err) => {
        this.testWriteSpeedError = err.error;
        this.saving = false;
      },
    });
  }

  public testAria2cConnection(): void {
    const settingAria2cUrl = this.tabs
      .find((m) => m.key === 'DownloadClient')
      .settings.find((m) => m.key === 'DownloadClient:Aria2cUrl').value as string;
    const settingAria2cSecret = this.tabs
      .find((m) => m.key === 'DownloadClient')
      .settings.find((m) => m.key === 'DownloadClient:Aria2cSecret').value as string;

    this.saving = true;
    this.testAria2cConnectionError = null;
    this.testAria2cConnectionSuccess = null;

    this.settingsService.testAria2cConnection(settingAria2cUrl, settingAria2cSecret).subscribe({
      next: (result) => {
        this.saving = false;
        this.testAria2cConnectionSuccess = result.version;
      },
      error: (err) => {
        this.testAria2cConnectionError = err.error;
        this.saving = false;
      },
    });
  }

  public registerMagnetHandler(): void {
    try {
      navigator.registerProtocolHandler('magnet', `${window.location.origin}/add?magnet=%s`);
      alert(
        'Success! Your browser will now prompt you to confirm and add the client as the default handler for magnet links.',
      );
    } catch (error) {
      alert('Magnet link registration failed.');
    }
  }
}

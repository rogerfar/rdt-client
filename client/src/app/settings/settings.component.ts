import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { Setting } from '../models/setting.model';
import { NgClass, KeyValuePipe } from '@angular/common';
import { Clipboard } from '@angular/cdk/clipboard';
import { FormsModule } from '@angular/forms';
import { Nl2BrPipe } from '../nl2br.pipe';
import { FileSizePipe } from '../filesize.pipe';
import { SettingsService } from '../settings.service';

@Component({
  selector: 'app-settings',
  templateUrl: './settings.component.html',
  styleUrls: ['./settings.component.scss'],
  imports: [NgClass, FormsModule, KeyValuePipe, Nl2BrPipe, FileSizePipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  standalone: true,
})
export class SettingsComponent implements OnInit {
  private settingsService = inject(SettingsService);
  private clipboard = inject(Clipboard);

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

  public apiKeyBusy = false;
  public apiKeyCopied = false;
  public apiKeyError: string = null;
  private apiKeyCopiedTimeout: ReturnType<typeof setTimeout>;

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

      this.rememberSavedValues();
    });
  }

  // Values as last loaded or saved. Only settings changed on this page are sent, so a save cannot undo a
  // setting changed elsewhere since the page was opened (the navbar pause button or speed slider).
  private savedValues = new Map<string, unknown>();

  private rememberSavedValues(): void {
    this.savedValues = new Map(this.tabs.flatMap((m) => m.settings).map((m) => [m.key, m.value] as [string, unknown]));
  }

  public ok(): void {
    this.saving = true;
    this.error = null;

    const settingsToSave = this.tabs
      .flatMap((m) => m.settings)
      .filter((m) => m.type !== 'Object' && m.key !== 'General:ApiKey')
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

  public generateApiKey(setting: Setting): void {
    if (
      setting.value &&
      !confirm('Generate a new API key? Applications using the current key will stop working until you update them.')
    ) {
      return;
    }

    this.startApiKeyAction();

    this.settingsService.generateApiKey().subscribe({
      next: (result) => this.setApiKey(setting, result.apiKey),
      error: (err) => this.failApiKeyAction(err, 'Unable to generate the API key.'),
    });
  }

  public removeApiKey(setting: Setting): void {
    if (!confirm('Remove the API key? Applications using it will stop working.')) {
      return;
    }

    this.startApiKeyAction();

    this.settingsService.removeApiKey().subscribe({
      next: () => this.setApiKey(setting, null),
      error: (err) => this.failApiKeyAction(err, 'Unable to remove the API key.'),
    });
  }

  public async copyApiKey(setting: Setting): Promise<void> {
    this.apiKeyError = null;
    this.apiKeyCopied = false;

    const apiKey = setting.value as string;

    // navigator.clipboard only exists in a secure context, and the client is often served over plain HTTP.
    if (window.isSecureContext && navigator.clipboard) {
      try {
        await navigator.clipboard.writeText(apiKey);
        this.showApiKeyCopied();

        return;
      } catch {
        // Fall back below.
      }
    }

    if (this.clipboard.copy(apiKey)) {
      this.showApiKeyCopied();
    } else {
      this.apiKeyError = 'Unable to copy the API key, select it and copy it manually.';
    }
  }

  private showApiKeyCopied(): void {
    clearTimeout(this.apiKeyCopiedTimeout);
    this.apiKeyCopied = true;
    this.apiKeyCopiedTimeout = setTimeout(() => (this.apiKeyCopied = false), 2000);
  }

  private startApiKeyAction(): void {
    this.apiKeyBusy = true;
    this.apiKeyCopied = false;
    this.apiKeyError = null;
  }

  // The key is already saved by the server: remember it as saved, without touching other unsaved changes.
  private setApiKey(setting: Setting, apiKey: string): void {
    setting.value = apiKey;
    this.savedValues.set(setting.key, apiKey);
    this.apiKeyBusy = false;
  }

  private failApiKeyAction(err: any, message: string): void {
    this.apiKeyBusy = false;
    this.apiKeyError = typeof err.error === 'string' && err.error ? err.error : message;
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

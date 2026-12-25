import {
  Component,
  DestroyRef,
  ElementRef,
  HostListener,
  OnInit,
  inject,
  ChangeDetectionStrategy,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router, RouterLink } from '@angular/router';
import { AuthService } from '../auth.service';
import { Profile } from '../models/profile.model';
import { SettingsService } from '../settings.service';
import { NgClass, DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { filter } from 'rxjs';

@Component({
  selector: 'app-navbar',
  templateUrl: './navbar.component.html',
  styleUrls: ['./navbar.component.scss'],
  imports: [RouterLink, NgClass, DatePipe, FormsModule],
  changeDetection: ChangeDetectionStrategy.Eager,
  standalone: true,
})
export class NavbarComponent implements OnInit {
  private destroyRef = inject(DestroyRef);
  private settingsService = inject(SettingsService);
  private authService = inject(AuthService);
  private router = inject(Router);
  private elementRef = inject(ElementRef);

  public showMobileMenu = false;

  public profile: Profile;
  public providerLink: string;
  public version: string;

  public speedLimitVisible = false;
  public speedLimitOpen = false;
  public speedLimit = 0;
  public speedLimitMax = 100;
  public speedLimitSaving = false;
  public speedLimitError: string;
  public speedLimitShared = false;
  public downloadsPaused = false;
  public downloadsPausedSaving = false;

  constructor() {
    this.router.events
      .pipe(
        filter((event): event is NavigationEnd => event instanceof NavigationEnd),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe(() => {
        this.showMobileMenu = false;
        this.speedLimitOpen = false;
        // Pick up downloader / speed changes made on the settings page
        this.loadSpeedLimit();
      });
  }

  @HostListener('document:click', ['$event'])
  public onDocumentClick(event: MouseEvent): void {
    if (!this.speedLimitOpen) {
      return;
    }

    const speedLimitElement = this.elementRef.nativeElement.querySelector('.speed-limit');

    if (speedLimitElement && !speedLimitElement.contains(event.target as Node)) {
      this.speedLimitOpen = false;
    }
  }

  ngOnInit(): void {
    this.loadSpeedLimit();

    this.settingsService
      .getProfile()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe((result) => {
        this.profile = result;

        switch (result.provider) {
          case 'RealDebrid':
            this.providerLink = 'https://real-debrid.com/?id=1348683';
            break;
          case 'AllDebrid':
            this.providerLink = 'https://alldebrid.com/?uid=2v91l&lang=en';
            break;
          case 'Premiumize':
            this.providerLink = 'https://www.premiumize.me/';
            break;
          case 'TorBox':
            this.providerLink = 'https://torbox.app/';
            break;
          case 'DebridLink':
            this.providerLink = 'https://debrid-link.com/';
            break;
          case 'Deepbrid':
            this.providerLink = 'https://www.deepbrid.com/';
            break;
          case 'HIGHWAY':
            this.providerLink = 'https://high-way.me/';
            break;
        }
      });

    this.settingsService
      .getVersion()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe((result) => {
        this.version = result.version;
      });
  }

  public toggleSpeedLimit(): void {
    this.speedLimitOpen = !this.speedLimitOpen;

    if (this.speedLimitOpen) {
      this.loadSpeedLimit();
    }
  }

  public saveSpeedLimit(): void {
    const value = Math.round(Number(this.speedLimit));
    this.speedLimit = Number.isFinite(value) && value > 0 ? Math.min(value, this.speedLimitMax) : 0;

    this.speedLimitSaving = true;
    this.speedLimitError = null;

    this.settingsService
      .updateValue('DownloadClient:MaxSpeed', this.speedLimit)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: () => {
          this.speedLimitSaving = false;
        },
        error: (err) => {
          this.speedLimitSaving = false;
          this.speedLimitError = err.error ?? 'Unable to save speed limit';
        },
      });
  }

  public toggleDownloadsPaused(): void {
    if (this.downloadsPausedSaving) {
      return;
    }

    const paused = !this.downloadsPaused;
    this.downloadsPausedSaving = true;

    this.settingsService
      .updateValue('General:DownloadsPaused', paused)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: () => {
          this.downloadsPaused = paused;
          this.downloadsPausedSaving = false;
        },
        error: (err) => {
          this.downloadsPausedSaving = false;
          console.error('Unable to change the download pause state', err);
        },
      });
  }

  public setSpeedLimitShared(shared: boolean): void {
    if (this.speedLimitShared === shared || this.speedLimitSaving) {
      return;
    }

    const previous = this.speedLimitShared;
    this.speedLimitShared = shared;
    this.speedLimitSaving = true;
    this.speedLimitError = null;

    this.settingsService
      .updateValue('DownloadClient:MaxSpeedShared', shared)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: () => {
          this.speedLimitSaving = false;
        },
        error: (err) => {
          this.speedLimitSaving = false;
          this.speedLimitShared = previous;
          this.speedLimitError = err.error ?? 'Unable to save speed limit mode';
        },
      });
  }

  public logout(): void {
    this.authService.logout().subscribe({ next: () => this.router.navigate(['/login']), error: console.error });
  }

  private loadSpeedLimit(): void {
    if (this.speedLimitSaving) {
      return;
    }

    this.settingsService
      .get()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (settings) => {
          const value = (key: string) => settings.find((m) => m.key === key)?.value;

          // DownloadClient enum: 0 = Bezzad
          this.speedLimitVisible = Number(value('DownloadClient:Client')) === 0;
          this.downloadsPaused = String(value('General:DownloadsPaused')).toLowerCase() === 'true';
          const shared = value('DownloadClient:MaxSpeedShared');
          this.speedLimitShared = String(shared).toLowerCase() === 'true';
          this.speedLimit = Math.max(Number(value('DownloadClient:MaxSpeed')) || 0, 0);

          const sliderMax = Number(value('DownloadClient:MaxSpeedSliderMax')) || 100;
          this.speedLimitMax = Math.max(sliderMax, this.speedLimit, 1);
        },
      });
  }
}

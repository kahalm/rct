import {
  ChangeDetectionStrategy, Component, ElementRef, EventEmitter, Input, OnChanges, OnDestroy, Output,
  SimpleChanges, ViewChild,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule } from '@angular/material/icon';
import { TranslatePipe } from '@ngx-translate/core';
import { Subscription } from 'rxjs';
import { CalculationService, ChapterVideoStatus } from './calculation.service';

/**
 * Review-Video eines Kapitels, abgespielt vom eigenen Server. Aufgeklappt wird es erst auf Klick:
 * dann holt die Komponente eine FRISCHE befristete Adresse (ein <video> kann keinen
 * Authorization-Header schicken). Läuft sie ab oder reißt das Laden ab, merkt sie sich die Stelle
 * und spielt nach „Retry" dort weiter.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.Default,
  selector: 'app-chapter-video',
  standalone: true,
  imports: [MatButtonModule, MatIconModule, TranslatePipe],
  template: `
    @if (src) {
      <video #player controls preload="metadata" playsinline [src]="src"
             [attr.aria-label]="'calc.videoReview.watch' | translate"
             (loadedmetadata)="onLoaded()" (play)="played.emit()" (error)="onError()"></video>
    } @else if (failed) {
      <p class="note" role="alert">{{ 'calc.videoReview.failed' | translate }}</p>
      <button type="button" mat-stroked-button [disabled]="busy" (click)="open()">
        <mat-icon>refresh</mat-icon> {{ 'common.retry' | translate }}
      </button>
    } @else if (status === 'Ready') {
      <button type="button" mat-stroked-button [disabled]="busy" (click)="open()">
        <mat-icon>play_arrow</mat-icon> {{ 'calc.videoReview.watch' | translate }}
      </button>
    } @else if (status === 'Preparing') {
      <p class="note">{{ 'calc.videoReview.preparing' | translate }}</p>
    } @else if (status) {
      <p class="note">{{ 'calc.videoReview.unavailable' | translate }}</p>
    }
    @if (youtubeUrl) {
      <a class="yt" [href]="youtubeUrl" target="_blank" rel="noopener">
        <mat-icon>open_in_new</mat-icon> YouTube
      </a>
    }
  `,
  styles: [`
    :host { display: block; }
    video {
      display: block; width: 100%; aspect-ratio: 16 / 9; max-height: 75vh;
      background: #000; border-radius: 6px;
    }
    .note { margin: 0 0 0.5rem; font-size: 0.9rem; font-style: italic; }
    .yt {
      display: inline-flex; align-items: center; gap: 4px; margin-top: 0.5rem;
      font-size: 0.8rem; color: inherit; opacity: 0.75;
    }
    .yt mat-icon { font-size: 14px; width: 14px; height: 14px; }
    button + .yt { margin-left: 0.75rem; }
  `],
})
export class ChapterVideoComponent implements OnChanges, OnDestroy {
  /** Irgendeine Stellung des Kapitels — der Server leitet Kapitel, Zugriff und Video daraus ab. */
  @Input({ required: true }) positionId!: number;
  /** Nur für Admins gesetzt (der Server liefert die Adresse sonst nicht). */
  @Input() youtubeUrl: string | null = null;
  /** Wiedergabe beginnt — der Trainer hält dann seine Uhr an. */
  @Output() played = new EventEmitter<void>();

  @ViewChild('player') private player?: ElementRef<HTMLVideoElement>;

  status: ChapterVideoStatus | null = null;
  src: string | null = null;
  failed = false;
  busy = false;

  private resumeAt = 0;
  private request?: Subscription;

  constructor(private api: CalculationService) {}

  ngOnChanges(changes: SimpleChanges): void {
    if (!changes['positionId']) return;
    this.status = null;
    this.src = null;
    this.failed = false;
    this.resumeAt = 0;
    this.load(false);
  }

  ngOnDestroy(): void {
    this.request?.unsubscribe();
  }

  /** Aufklappen bzw. nach einem Fehler neu versuchen — immer mit frischer Adresse. */
  open(): void { this.load(true); }

  private load(play: boolean): void {
    this.request?.unsubscribe();
    this.busy = true;
    this.request = this.api.getChapterVideo(this.positionId).subscribe({
      next: res => {
        this.busy = false;
        this.failed = false;
        this.status = res.status;
        // ngsw-bypass: der Service Worker fasst die (Range-)Anfragen gar nicht erst an.
        if (play && res.url) this.src = res.url + '?ngsw-bypass=true';
      },
      error: () => { this.busy = false; this.failed = true; },
    });
  }

  onLoaded(): void {
    const video = this.player?.nativeElement;
    if (!video) return;
    if (this.resumeAt > 0) video.currentTime = this.resumeAt;
    // Der Klick auf „Watch" meint Abspielen; lehnt der Browser ab, bleibt der Play-Knopf.
    video.play().catch(() => { /* Autoplay nicht erlaubt */ });
  }

  onError(): void {
    // Vor dem Laden der Metadaten steht currentTime auf 0 — die gemerkte Stelle dann behalten.
    this.resumeAt = this.player?.nativeElement.currentTime || this.resumeAt;
    this.src = null;
    this.failed = true;
  }
}

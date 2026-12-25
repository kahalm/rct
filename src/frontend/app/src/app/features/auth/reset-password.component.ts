import { Component, ChangeDetectionStrategy, OnInit } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule, Router, ActivatedRoute } from '@angular/router';
import { MatCardModule } from '@angular/material/card';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatButtonModule } from '@angular/material/button';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { retry, throwError, timeout, timer } from 'rxjs';
import { AuthService, ResetInfo } from '../../core/auth.service';
import { SnackbarService } from '../../core/snackbar.service';
import { extractHttpErrorMessage } from '../../core/http-error';

/**
 * Neues Passwort über den Reset-Link setzen (?token= aus der Mail). Aus RookHub
 * portiert und auf RCT reduziert: ein Passwortfeld (min. 8 Zeichen wie bei der
 * Registrierung); ohne/mit ungültigem Token erklärt dieselbe „invalid"-Meldung.
 * Ist das Konto mit RookHub verbunden, lässt sich die Verbindung gleich mit trennen — nie vorausgewählt: wer sich
 * selbst über RookHub anmeldet, bekäme sonst beim nächsten Mal ein zweites, leeres Konto.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.Default,
  selector: 'app-reset-password',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, MatCardModule, MatFormFieldModule, MatInputModule, MatButtonModule, MatCheckboxModule, TranslatePipe],
  template: `
    <div class="auth-container">
      <mat-card>
        <mat-card-header>
          <mat-card-title>{{ 'auth.reset.title' | translate }}</mat-card-title>
        </mat-card-header>
        <mat-card-content>
          @if (!token) {
            <p class="auth-info">{{ 'auth.reset.invalid' | translate }}</p>
          } @else {
            <form (ngSubmit)="onSubmit()" class="auth-form">
              <mat-form-field appearance="outline">
                <mat-label>{{ 'auth.reset.passwordLabel' | translate }}</mat-label>
                <input matInput type="password" [(ngModel)]="password" name="password" required minlength="8" autofocus>
                <mat-hint>{{ 'auth.reset.passwordHint' | translate }}</mat-hint>
              </mat-form-field>
              @if (info?.rookHubLinked) {
                <div class="rookhub">
                  <p>{{ (info?.rookHubUsername ? 'profile.rookhub.linkedTo' : 'profile.rookhub.linkedUnknown') | translate: { name: info?.rookHubUsername } }}</p>
                  <mat-checkbox [(ngModel)]="disconnectRookHub" name="disconnectRookHub">{{ 'auth.reset.disconnectRookHub' | translate }}</mat-checkbox>
                  <p class="hint">{{ 'auth.reset.disconnectRookHubHint' | translate }}</p>
                </div>
              }
              @if (infoFailed) {
                <p class="auth-info" role="status">{{ 'auth.reset.rookHubUnknown' | translate }}</p>
              }
              <button mat-raised-button color="primary" type="submit" [disabled]="loading || checking || password.length < 8">
                {{ loading ? ('auth.reset.submitting' | translate) : ('auth.reset.submit' | translate) }}
              </button>
            </form>
          }
        </mat-card-content>
        <mat-card-actions>
          <a mat-button routerLink="/forgot-password">{{ 'auth.forgot.title' | translate }}</a>
          <a mat-button routerLink="/login">{{ 'auth.forgot.backToLogin' | translate }}</a>
        </mat-card-actions>
      </mat-card>
    </div>
  `,
  styles: [`
    .auth-container { display: flex; flex-direction: column; justify-content: center; align-items: center; min-height: 80vh; }
    mat-card { width: 400px; max-width: 90vw; }
    .auth-info { background: rgba(144, 202, 249, 0.15); border-left: 3px solid #90caf9; padding: 0.6rem 0.8rem; border-radius: 4px; margin: 0.5rem 0 0; font-size: 0.9rem; }
    .auth-form { display: flex; flex-direction: column; gap: 0.75rem; padding-top: 1rem; }
    mat-form-field { width: 100%; }
    .rookhub { margin-top: 0.5rem; font-size: 0.9rem; overflow-wrap: anywhere; }
    .rookhub p { margin: 0; }
    .hint { opacity: 0.8; }
  `]
})
export class ResetPasswordComponent implements OnInit {
  token = '';
  password = '';
  loading = false;
  info: ResetInfo | null = null;
  disconnectRookHub = false;
  /** Die Auskunft zum Link steht noch aus: erst danach absenden, sonst fehlte die Frage nach der Verbindung. */
  checking = false;
  /** Keine Auskunft, obwohl der Link gelten kann: das darf nicht wie „nicht verbunden" aussehen. */
  infoFailed = false;

  constructor(private auth: AuthService, private router: Router, private route: ActivatedRoute, private snackbar: SnackbarService, private translate: TranslateService) {
    this.token = this.route.snapshot.queryParams['token'] || '';
  }

  ngOnInit(): void {
    if (!this.token) return;
    this.checking = true;
    this.auth.resetInfo(this.token).pipe(
      timeout(10_000),
      // 401 = Link ungültig: daran ändert ein zweiter Versuch nichts.
      retry({ count: 1, delay: err => err?.status === 401 ? throwError(() => err) : timer(2000) }),
    ).subscribe({
      next: info => { this.info = info; this.checking = false; },
      // Das Absenden bleibt möglich: es sagt, ob der Link gilt, und Trennen geht auch im Profil.
      error: err => { this.infoFailed = err?.status !== 401; this.checking = false; },
    });
  }

  onSubmit(): void {
    this.loading = true;
    this.auth.resetPassword(this.token, this.password, this.disconnectRookHub).subscribe({
      next: () => {
        this.snackbar.success(this.translate.instant('auth.reset.success'));
        this.router.navigate(['/login']);
      },
      error: (err) => {
        this.loading = false;
        const msg = extractHttpErrorMessage(err, this.translate.instant('auth.reset.invalid'));
        this.snackbar.warn(msg);
      }
    });
  }
}

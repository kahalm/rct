import { Component, ChangeDetectionStrategy, OnInit } from '@angular/core';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { MatCardModule } from '@angular/material/card';
import { MatButtonModule } from '@angular/material/button';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { AuthService } from '../../core/auth.service';
import { RookHubService } from '../../core/rookhub.service';
import { SnackbarService } from '../../core/snackbar.service';
import { extractHttpErrorMessage } from '../../core/http-error';

/**
 * Rückkehr von RookHub (/auth/rookhub#code=…&state=…). Der Code steht im Fragment, damit er in keinem Server-Log und
 * keinem Referer landet, und verschwindet sofort aus Adresszeile und Verlauf. Ob er zu diesem Browser gehört, prüft der
 * Server am Cookie.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.Default,
  selector: 'app-rookhub-callback',
  standalone: true,
  imports: [RouterModule, MatCardModule, MatButtonModule, TranslatePipe],
  template: `
    <div class="auth-container">
      <mat-card>
        <mat-card-header>
          <mat-card-title>{{ 'auth.rookhub.title' | translate }}</mat-card-title>
        </mat-card-header>
        <mat-card-content>
          @if (error) {
            <p class="auth-error" role="alert">{{ error }}</p>
          } @else {
            <p class="muted" role="status">{{ 'auth.rookhub.working' | translate }}</p>
          }
        </mat-card-content>
        @if (error) {
          <mat-card-actions>
            <a mat-raised-button color="primary" [routerLink]="backUrl">{{ (loggedIn ? 'auth.rookhub.backToProfile' : 'auth.forgot.backToLogin') | translate }}</a>
          </mat-card-actions>
        }
      </mat-card>
    </div>
  `,
  styles: [`
    .auth-container { display: flex; flex-direction: column; justify-content: center; align-items: center; min-height: 80vh; }
    mat-card { width: 400px; max-width: 90vw; }
    .auth-error { background: rgba(244, 67, 54, 0.12); border-left: 3px solid #f44336; padding: 0.6rem 0.8rem; border-radius: 4px; margin: 0.75rem 0 0; font-size: 0.9rem; overflow-wrap: anywhere; }
    .muted { margin: 0.75rem 0 0; opacity: 0.7; }
    mat-card-actions { padding: 1rem; }
  `]
})
export class RookHubCallbackComponent implements OnInit {
  error = '';

  constructor(private auth: AuthService, private rookhub: RookHubService, private route: ActivatedRoute,
              private router: Router, private snackbar: SnackbarService, private translate: TranslateService) {}

  get loggedIn(): boolean { return this.auth.isLoggedIn; }
  get backUrl(): string { return this.loggedIn ? '/profile' : '/login'; }

  ngOnInit(): void {
    const params = new URLSearchParams(this.route.snapshot.fragment ?? '');
    history.replaceState(history.state, '', location.pathname);

    const code = params.get('code');
    const state = params.get('state');
    if (!code || !state) {
      // Abgebrochen — oder die Seite wurde ohne Vorgang geöffnet.
      if (params.get('error')) this.snackbar.show(this.translate.instant('auth.rookhub.cancelled'));
      this.router.navigateByUrl(this.backUrl, { replaceUrl: true });
      return;
    }

    this.rookhub.complete(code, state).subscribe({
      next: res => {
        if (res.auth) this.auth.adopt(res.auth);
        if (res.returnUrl === '/profile') this.snackbar.success(this.translate.instant(res.auth ? 'auth.rookhub.confirmed' : 'auth.rookhub.connected'));
        this.router.navigateByUrl(res.returnUrl || '/trial', { replaceUrl: true });
      },
      error: err => { this.error = extractHttpErrorMessage(err, this.translate.instant('common.error')); },
    });
  }
}

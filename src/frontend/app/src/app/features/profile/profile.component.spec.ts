import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { TranslateService, provideTranslateService } from '@ngx-translate/core';
import { Profile } from '../../core/profile.service';
import { ProfileComponent } from './profile.component';

/** Karte „RookHub-Konto": welches Konto verbunden ist, und Trennen nur, wenn man danach noch hineinkommt. */
describe('Profil mit RookHub-Verbindung', () => {
  function card(p: Partial<Profile>): { text: string; disconnect: boolean } {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), provideTranslateService()] });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', { profile: { rookhub: { linkedTo: 'Connected to {{name}}', linkedUnknown: 'Connected to some account', disconnect: 'Disconnect' } } });
    translate.use('en');
    const http = TestBed.inject(HttpTestingController);
    const page = TestBed.createComponent(ProfileComponent);
    page.detectChanges();
    http.expectOne('/api/profile').flush({ username: 'me', email: 'me@t.local', hasPassword: true, rookHubLinked: true, rookHubUsername: null,
      viaRookHub: false, rookHubFresh: false, isAdmin: false, createdAt: '2026-12-01T10:00:00Z', ...p });
    http.expectOne('/api/auth/rookhub').flush({ enabled: false });
    page.detectChanges();
    const el: HTMLElement = page.nativeElement;
    return { text: el.textContent ?? '', disconnect: [...el.querySelectorAll('button')].some(b => b.textContent?.trim() === 'Disconnect') };
  }

  it('nennt den Namen des verbundenen Kontos', () => {
    const { text, disconnect } = card({ rookHubUsername: 'Magnus <b>' });
    expect(text).toContain('Connected to Magnus <b>');
    expect(disconnect).toBeTrue();
  });

  it('bleibt neutral, solange der Name nicht bekannt ist', () => {
    expect(card({}).text).toContain('Connected to some account');
  });

  it('bietet ohne eigenes Passwort kein Trennen an', () => {
    expect(card({ hasPassword: false, rookHubUsername: 'Magnus' }).disconnect).toBeFalse();
  });
});

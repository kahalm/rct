import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed, fakeAsync, tick } from '@angular/core/testing';
import { ActivatedRoute, provideRouter } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { authInterceptor } from '../../core/auth.interceptor';
import { AuthService } from '../../core/auth.service';
import { ResetPasswordComponent } from './reset-password.component';

const INFO = '/api/auth/reset-password/info';
const RESET = '/api/auth/reset-password';

/** Neues Passwort über den Link: die RookHub-Verbindung lässt sich dabei trennen, wenn es eine gibt. */
describe('Seite „neues Passwort setzen"', () => {
  let http: HttpTestingController;
  let page: ComponentFixture<ResetPasswordComponent>;

  function open(token: string | null = 'tok'): void {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(withInterceptors([authInterceptor])), provideHttpClientTesting(), provideRouter([]), provideTranslateService(),
      { provide: ActivatedRoute, useValue: { snapshot: { queryParams: token ? { token } : {} } } },
    ] });
    http = TestBed.inject(HttpTestingController);
    page = TestBed.createComponent(ResetPasswordComponent);
    page.detectChanges();
  }
  const box = () => (page.nativeElement as HTMLElement).querySelector<HTMLInputElement>('input[type=checkbox]');
  const button = () => (page.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('button[type=submit]')!;
  const notice = () => (page.nativeElement as HTMLElement).textContent!.includes('auth.reset.rookHubUnknown');
  function fail(status: number): void {
    const req = http.expectOne(INFO);
    if (status) req.flush({ message: 'x' }, { status, statusText: 'x' });
    else req.error(new ProgressEvent('error'));
    page.detectChanges();
  }
  function info(rookHubLinked: boolean, rookHubUsername: string | null = null): void {
    const req = http.expectOne(INFO);
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ token: 'tok' });
    req.flush({ rookHubLinked, rookHubUsername });
    page.detectChanges();
  }
  function submit(): unknown {
    page.componentInstance.password = 'long enough';
    page.componentInstance.onSubmit();
    return http.expectOne(RESET).request.body;
  }
  afterEach(() => http.verify());

  it('bietet das Trennen nur bei einer Verbindung an, nicht vorausgewählt', () => {
    open();
    expect(box()).toBeNull();
    info(true, 'Magnus');
    expect(box()!.checked).toBeFalse();
    expect(submit()).toEqual({ token: 'tok', newPassword: 'long enough', disconnectRookHub: false });
  });

  it('meldet das Kreuz mit dem neuen Passwort', async () => {
    open();
    info(true);
    await page.whenStable();
    box()!.click();
    expect(submit()).toEqual({ token: 'tok', newPassword: 'long enough', disconnectRookHub: true });
  });

  it('zeigt ohne Verbindung und ohne Token nichts davon', () => {
    open();
    info(false);
    expect(box()).toBeNull();
    expect(notice()).toBeFalse();
    TestBed.resetTestingModule();
    open(null);
    http.expectNone(INFO);
  });

  function openWithPassword(): void {
    open();
    page.componentInstance.password = 'long enough';
    page.changeDetectorRef.markForCheck();
    page.detectChanges();
  }

  for (const status of [0, 429, 503]) {
    it(`fragt bei ${status} einmal nach und verweist dann aufs Profil; absenden geht trotzdem`, fakeAsync(() => {
      openWithPassword();
      fail(status);
      expect(button().disabled).toBeTrue();
      expect(notice()).toBeFalse();
      tick(2000);
      fail(status);
      expect(notice()).toBeTrue();
      expect(box()).toBeNull();
      expect(button().disabled).toBeFalse();
      expect(submit()).toEqual({ token: 'tok', newPassword: 'long enough', disconnectRookHub: false });
    }));
  }

  it('fragt nach der Verbindung, wenn erst der zweite Versuch gelingt', fakeAsync(() => {
    open();
    fail(503);
    tick(2000);
    info(true, 'Magnus');
    expect(box()).not.toBeNull();
    expect(notice()).toBeFalse();
  }));

  it('hält das Absenden nicht auf, wenn gar keine Antwort kommt', fakeAsync(() => {
    openWithPassword();
    tick(10_000);
    expect(http.expectOne(INFO).cancelled).toBeTrue();
    tick(2000);
    tick(10_000);
    expect(http.expectOne(INFO).cancelled).toBeTrue();
    page.detectChanges();
    expect(notice()).toBeTrue();
    expect(button().disabled).toBeFalse();
  }));

  it('sagt bei einem ungültigen Link nichts über RookHub und fragt nicht nach', fakeAsync(() => {
    openWithPassword();
    fail(401);
    tick(5000);
    expect(notice()).toBeFalse();
    expect(button().disabled).toBeFalse();
  }));

  it('meldet bei einem ungültigen Link niemanden ab, der hier angemeldet ist', () => {
    open(null);
    const auth = TestBed.inject(AuthService);
    spyOnProperty(auth, 'isLoggedIn').and.returnValue(true);
    const logout = spyOn(auth, 'logout');
    auth.resetInfo('old').subscribe({ error: () => undefined });
    http.expectOne(INFO).flush({ message: 'Invalid or expired reset token.' }, { status: 401, statusText: 'Unauthorized' });
    expect(logout).not.toHaveBeenCalled();
  });
});

import { Injectable, Injector } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { BehaviorSubject, Observable, tap } from 'rxjs';
import { Router } from '@angular/router';
import { CourseStateService } from './course-state.service';

export interface AuthResponse {
  token: string;
  username: string;
  userId: number;
  isAdmin: boolean;
}

export interface ResetInfo {
  rookHubLinked: boolean;
  /** null, solange der Name nicht bekannt ist. */
  rookHubUsername: string | null;
}

/**
 * Auth-Zustand (JWT in localStorage) — aus RookHub portiert und auf RCT reduziert:
 * kein Impersonation/RBAC/Offline/Discord/Anon-Claim; E-Mail ist bei der Registrierung PFLICHT.
 */
@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly apiUrl = '/api/auth';
  private readonly storageKey = 'rct_user';
  private currentUserSubject = new BehaviorSubject<AuthResponse | null>(this.getStoredUser());
  currentUser$ = this.currentUserSubject.asObservable();

  constructor(private http: HttpClient, private router: Router, private injector: Injector) {}


  get isLoggedIn(): boolean {
    return this.getValidUser() !== null;
  }

  get token(): string | null {
    return this.getValidUser()?.token ?? null;
  }

  get currentUser(): AuthResponse | null {
    return this.getValidUser();
  }

  get isAdmin(): boolean {
    return this.getValidUser()?.isAdmin ?? false;
  }

  /**
   * Liefert den aktuellen User, loggt aber bei abgelaufenem Token automatisch
   * aus — eine abgelaufene Session gilt damit sofort als ausgeloggt, nicht erst
   * nach dem naechsten 401 vom Server.
   */
  private getValidUser(): AuthResponse | null {
    const user = this.currentUserSubject.value;
    if (user && this.isTokenExpired(user.token)) {
      localStorage.removeItem(this.storageKey);
      this.currentUserSubject.next(null);
      return null;
    }
    return user;
  }

  private isTokenExpired(token: string): boolean {
    try {
      const base64 = token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
      const payload = JSON.parse(atob(base64));
      return !!payload.exp && payload.exp * 1000 < Date.now();
    } catch {
      return true; // unparsebares Token -> als abgelaufen behandeln
    }
  }

  /** Registrieren — E-Mail ist bei RCT Pflicht (kein null wie bei RookHub). */
  register(username: string, email: string, password: string): Observable<AuthResponse> {
    return this.http.post<AuthResponse>(`${this.apiUrl}/register`, { username, email, password })
      .pipe(tap(res => this.storeUser(res)));
  }

  login(username: string, password: string): Observable<AuthResponse> {
    return this.http.post<AuthResponse>(`${this.apiUrl}/login`, { username, password })
      .pipe(tap(res => this.storeUser(res)));
  }

  /** Eine fertige Anmeldung übernehmen („Sign in with RookHub"), auch anstelle eines anderen Kontos. */
  adopt(user: AuthResponse): void {
    this.injector.get(CourseStateService).clear();
    this.storeUser(user);
  }

  /**
   * Passwort des eingeloggten Users ändern (aktuelles + neues Passwort). Der Server rotiert
   * dabei den Security-Stamp und liefert ein FRISCHES Token zurück — das alte würde binnen
   * 60 s ungültig (stiller Logout). Deshalb hier sofort speichern.
   */
  changePassword(currentPassword: string | null, newPassword: string): Observable<AuthResponse> {
    return this.http.put<AuthResponse>(`${this.apiUrl}/change-password`, { currentPassword, newPassword })
      .pipe(tap(res => this.storeUser(res)));
  }

  /** „Passwort vergessen": Server verschickt ggf. einen Reset-Link, antwortet aber IMMER neutral 200. */
  forgotPassword(email: string): Observable<void> {
    return this.http.post<void>(`${this.apiUrl}/forgot-password`, { email });
  }

  /** Neues Passwort mit dem Einmal-Token aus der Reset-Mail setzen (401 bei ungültig/abgelaufen). */
  resetPassword(token: string, newPassword: string, disconnectRookHub: boolean): Observable<void> {
    return this.http.post<void>(`${this.apiUrl}/reset-password`, { token, newPassword, disconnectRookHub });
  }

  /** Ist das Konto zu diesem Reset-Link mit RookHub verbunden? 401 ohne gültigen Link. */
  resetInfo(token: string): Observable<ResetInfo> {
    return this.http.post<ResetInfo>(`${this.apiUrl}/reset-password/info`, { token });
  }

  /** Eigenes Konto endgültig löschen (Passwort bzw. frische RookHub-Bestätigung); bei Erfolg wird sofort ausgeloggt. */
  deleteAccount(password: string | null): Observable<void> {
    return this.http.delete<void>('/api/profile/account', { body: { password } })
      .pipe(tap(() => this.logout()));
  }

  /**
   * Nach einer Profil-Änderung den Anzeigenamen im gespeicherten User nachziehen
   * (Toolbar zeigt sofort den neuen Namen). Token/Claims bleiben unverändert —
   * fürs LOGIN gilt der neue Name serverseitig ohnehin ab sofort.
   */
  updateStoredUsername(username: string): void {
    const user = this.currentUserSubject.value;
    if (!user) return;
    const updated = { ...user, username };
    localStorage.setItem(this.storageKey, JSON.stringify(updated));
    this.currentUserSubject.next(updated);
  }

  logout(): void {
    localStorage.removeItem(this.storageKey);
    this.currentUserSubject.next(null);
    // Kurszugangs-Cache leeren — der naechste User am Geraet startet mit unbekanntem Zustand.
    this.injector.get(CourseStateService).clear();
    this.router.navigate(['/login']);
  }

  private storeUser(user: AuthResponse): void {
    localStorage.setItem(this.storageKey, JSON.stringify(user));
    this.currentUserSubject.next(user);
    // Brett-Einstellungen vom Server nachziehen (überschreibt localStorage).
    import('./preferences.service').then(m => {
      this.injector.get(m.PreferencesService).loadFromServer();
    });
  }

  private getStoredUser(): AuthResponse | null {
    try {
      const stored = localStorage.getItem(this.storageKey);
      if (!stored) return null;
      const user: AuthResponse = JSON.parse(stored);
      if (this.isTokenExpired(user.token)) {
        localStorage.removeItem(this.storageKey);
        return null;
      }
      return user;
    } catch {
      try { localStorage.removeItem(this.storageKey); } catch { }
      return null;
    }
  }
}

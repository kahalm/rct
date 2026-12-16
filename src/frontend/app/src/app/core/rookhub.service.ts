import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, catchError, map, of, tap } from 'rxjs';
import { AuthResponse } from './auth.service';

export interface RookHubResult {
  /** Neue Anmeldung; null nach dem Verbinden (die laufende Sitzung bleibt). */
  auth: AuthResponse | null;
  returnUrl: string | null;
}

/**
 * „Sign in with RookHub". Jeder Weg beginnt mit einem Aufruf, der den Vorgang in einem HttpOnly-Cookie an diesen
 * Browser bindet, und verlässt dann die Seite; zurück geht es über /auth/rookhub (RookHubCallbackComponent).
 */
@Injectable({ providedIn: 'root' })
export class RookHubService {
  private readonly apiUrl = '/api/auth/rookhub';

  constructor(private http: HttpClient) {}

  /** Eingerichtet? Ohne Auskunft bleibt der Knopf weg. */
  enabled(): Observable<boolean> {
    return this.http.get<{ enabled: boolean }>(this.apiUrl).pipe(map(r => r.enabled), catchError(() => of(false)));
  }

  signIn(returnUrl: string): Observable<unknown> {
    return this.begin('/start', { returnUrl });
  }

  /** Das angemeldete Konto verbinden — verlangt sein Passwort. */
  connect(currentPassword: string): Observable<unknown> {
    return this.begin('/link/start', { currentPassword });
  }

  /** Konto ohne Passwort: vor heiklen Änderungen erneut ausweisen. */
  confirm(): Observable<unknown> {
    return this.begin('/confirm/start', {});
  }

  complete(code: string, state: string): Observable<RookHubResult> {
    return this.http.post<RookHubResult>(`${this.apiUrl}/complete`, { code, state });
  }

  disconnect(): Observable<void> {
    return this.http.delete<void>(`${this.apiUrl}/link`);
  }

  private begin(path: string, body: object): Observable<unknown> {
    return this.http.post<{ url: string }>(this.apiUrl + path, body).pipe(tap(r => location.assign(r.url)));
  }
}

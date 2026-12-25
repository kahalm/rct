import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';

export interface Profile {
  username: string;
  /** Leer, wenn das Konto keine eigene Adresse hat (nur über RookHub entstanden). */
  email: string;
  hasPassword: boolean;
  rookHubLinked: boolean;
  /** Name des verbundenen RookHub-Kontos; null, solange er nicht bekannt ist. */
  rookHubUsername: string | null;
  /** Diese Sitzung stammt aus „Sign in with RookHub". */
  viaRookHub: boolean;
  /** Frisch genug über RookHub angemeldet, um ohne Passwort Heikles zu ändern. */
  rookHubFresh: boolean;
  isAdmin: boolean;
  createdAt: string;
}

/**
 * Eigenes Profil (GET/PUT /api/profile) — bewusst schlank: RCT kennt nur die
 * Konto-Basisdaten (Benutzername + E-Mail), kein RookHub-Schachprofil.
 */
@Injectable({ providedIn: 'root' })
export class ProfileService {
  private readonly apiUrl = '/api/profile';

  constructor(private http: HttpClient) {}

  get(): Observable<Profile> {
    return this.http.get<Profile>(this.apiUrl);
  }

  /**
   * PUT liefert das aktualisierte Profil zurück; 409 { message } bei Duplikat/Leer-E-Mail.
   * Eine E-Mail-ÄNDERUNG verlangt zusätzlich das aktuelle Passwort (sonst 401 { message }) —
   * Schutz gegen Konto-Übernahme über eine offen gelassene Session.
   */
  update(dto: { username?: string; email?: string; currentPassword?: string }): Observable<Profile> {
    return this.http.put<Profile>(this.apiUrl, dto);
  }

  /** Guidelines als gesehen markieren — das Einmal-Popup gilt je KONTO, nicht je Gerät. */
  markGuidelinesSeen(): Observable<void> {
    return this.http.put<void>(`${this.apiUrl}/guidelines-seen`, {});
  }
}

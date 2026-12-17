import { Injectable, computed, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { AuthSessionService, normalizeLocalReturnUrl } from '../auth/auth-session.service';

@Injectable()
export class SignInViewModel {
  private readonly auth = inject(AuthSessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);

  private readonly queryParams = toSignal(this.route.queryParamMap);

  private readonly returnUrl = computed(() =>
    normalizeLocalReturnUrl(this.queryParams()?.get('returnUrl')),
  );

  readonly heading = computed(() =>
    this.auth.isGuest() ? 'Upgrade to an operator account' : 'Sign in to Hero Ops',
  );

  readonly subtitle = computed(() =>
    this.auth.isGuest()
      ? 'This route requires an authenticated OAuth PKCE session. Your guest session will be upgraded automatically.'
      : 'Authenticate interactively via OAuth 2.0 PKCE or continue with a scoped guest session.',
  );

  readonly errorMessage = computed(() => {
    const code = this.queryParams()?.get('error');
    if (!code) return null;
    return `Sign-in did not complete (${code}). Please try again.`;
  });

  readonly statusNotice = computed(() => this.auth.statusNotice());

  readonly canContinueAsGuest = computed(
    () =>
      !this.auth.isAuthenticated() &&
      !this.auth.isGuest() &&
      this.auth.guestPolicy().enabled &&
      this.queryParams()?.get('allowGuest') === '1',
  );

  signIn(): void {
    this.auth.login(this.returnUrl());
  }

  async continueAsGuest(): Promise<void> {
    const started = await this.auth.startGuest();
    if (started) {
      await this.router.navigateByUrl(this.returnUrl());
    }
  }
}

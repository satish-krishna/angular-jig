import { Component, inject } from '@angular/core';
import { NgIcon } from '@ng-icons/core';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmH1, HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { SignInViewModel } from './sign-in.view-model';

@Component({
  selector: 'app-sign-in',
  providers: [SignInViewModel],
  imports: [HlmCardImports, HlmButtonImports, HlmIconImports, NgIcon, HlmH1, HlmMuted, HlmSmall],
  templateUrl: './sign-in.html',
  styleUrl: './sign-in.css',
})
export class SignIn {
  protected readonly vm = inject(SignInViewModel);
}

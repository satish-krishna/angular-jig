import { Component } from '@angular/core';
import { HlmH1, HlmLead } from '@spartan-ng/helm/typography';
import { APP_NAME } from '../app-name';

/** The permanent landing page. It names no sample: replace its content with your application's first screen. */
@Component({
  selector: 'app-home',
  imports: [HlmH1, HlmLead],
  templateUrl: './home.html',
  styleUrl: './home.css',
})
export class Home {
  protected readonly appName = APP_NAME;
}

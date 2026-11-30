//go:build darwin || linux

package server

import "testing"

// Separate, opt-in selection; neither the historical matrix nor the default
// catalog changes. Expectations describe decoded wire data, not policy output.
const gmailDraftCaseJSON = `[{
  "tool": "gmail.gmail_tools.draft_gmail_message",
  "args": {"subject":"Offline draft café", "body":"Hello <world> & café\nAnother line", "include_signature":false},
  "scopes": ["https://www.googleapis.com/auth/gmail.compose"],
  "method":"POST", "origin":"https://gmail.googleapis.com", "path":"/gmail/v1/users/me/drafts",
  "query":{"alt":"json"},
  "body":{"from":"fake@example.test", "subject":"Offline draft café", "text":"Hello <world> & café\nAnother line",
          "html":"<div dir=\"ltr\"><div>Hello &lt;world&gt; &amp; café</div><div>Another line</div></div>"}
}]`

func TestGoogleGmailDraftHostAcceptance(t *testing.T) {
	runGoogleHostAcceptance(t, gmailDraftCaseJSON, 1, "--gmail-draft", []googleHostMode{
		{name: "missing-literal-compose", insufficientScopes: []string{"openid", "email", "https://mail.google.com/"}},
		// Operator policy and the tool still require gmail.compose; only the issuer omits it.
		{name: "approved-but-issuer-withholds-compose", withheldGrant: []string{"openid", "email"}},
		{name: "permission-and-disconnect", wantSuccessText: "Draft created! Draft ID: offline-draft", journal: singleActionJournal},
		{name: "ambiguous-post-dispatch", flag: "--ambiguous", wantError: true, journal: singleActionJournal},
	})
}

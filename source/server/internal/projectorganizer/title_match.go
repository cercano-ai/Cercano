package projectorganizer

import (
	"strings"
	"unicode"
	"unicode/utf8"
)

// suggestByTitle gives each uncertain chat (omitted or marked "review" in a
// validated response) the one project whose whole name appears in its title.
// Names are the existing projects and the new labels proposed in any
// validated chunk. Chats matching no name, or more than one, stay in review.
// titles maps local chat refs to the filtered titles already sent to the
// model; no other data is read. Results are updated in place.
func suggestByTitle(existing []ExistingProject, results []ChunkResult, titles map[string]string) {
	type target struct {
		key  string
		dest Assignment
	}
	var targets []target
	add := func(name string, dest Assignment) {
		_, key, ok := normalizeLabel(name, DefaultMaxLabelRunes)
		if ok && safeLabel(name, DefaultMaxLabelRunes) && strings.ContainsFunc(key, isWordRune) {
			targets = append(targets, target{key, dest})
		}
	}
	for _, p := range existing {
		add(p.Name, Assignment{Kind: KindExisting, ProjectRef: p.Ref})
	}
	proposed := map[string]bool{}
	for _, r := range results {
		for _, a := range r.Assignments {
			if key := strings.ToLower(a.Label); a.Kind == KindNew && !proposed[key] {
				proposed[key] = true
				add(a.Label, Assignment{Kind: KindNew, Label: a.Label})
			}
		}
	}

	// Redaction markers are not title words.
	unmark := strings.NewReplacer(redactedSecret, "\x00", redactedPath, "\x00", redactedLink, "\x00")
	for _, r := range results {
		for i := range r.Assignments {
			a := &r.Assignments[i]
			if !r.uncertain[a.ChatRef] {
				continue
			}
			title := titles[a.ChatRef]
			cut := utf8.RuneCountInString(title) >= maxSentTitleRunes
			title = strings.ToLower(unmark.Replace(title))
			matches := 0
			var dest Assignment
			for _, t := range targets {
				if containsWholeName(title, t.key, cut) {
					matches++
					dest = t.dest
				}
			}
			if matches == 1 {
				dest.ChatRef = a.ChatRef
				*a = dest
			}
		}
	}
}

// containsWholeName reports whether name occurs in title with no word
// character directly before or after it. When cut is set the title may have
// been shortened mid-word, so an occurrence at its very end does not count.
func containsWholeName(title, name string, cut bool) bool {
	for from := 0; ; {
		i := strings.Index(title[from:], name)
		if i < 0 {
			return false
		}
		start := from + i
		end := start + len(name)
		before, _ := utf8.DecodeLastRuneInString(title[:start])
		after, _ := utf8.DecodeRuneInString(title[end:])
		if (start == 0 || !isWordRune(before)) && (end < len(title) && !isWordRune(after) || end == len(title) && !cut) {
			return true
		}
		_, size := utf8.DecodeRuneInString(title[start:])
		from = start + size
	}
}

func isWordRune(c rune) bool {
	return c == '_' || unicode.IsLetter(c) || unicode.IsNumber(c) || unicode.IsMark(c)
}

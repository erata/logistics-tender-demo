# Public release checklist

For the owner, before the repository or a new version becomes public.

## Secrets and privacy

- [ ] `git status --ignored` shows `.env` and `.env.keycloak` as ignored, and `git ls-files` lists neither.
- [ ] Review the branches and tags that will be visible. Push only the intended refs and avoid `git push --mirror`.
- [ ] Search the files **and the whole history** for secrets, for example with a local run of `gitleaks git`. Report findings without printing the values. Do not rewrite history without the owner's approval.
- [ ] No real companies, people, internal URLs, machine names or absolute personal paths in files, commit messages and screenshots.
- [ ] Commit author names and e-mail addresses are the ones the owner wants to show.
- [ ] Documentation is generic and in English. There are no personal or interview notes.

## Dependencies and licenses

- [ ] `dotnet list LogisticsTenderDemo.slnx package --vulnerable --include-transitive` reports nothing.
- [ ] The licenses of all NuGet packages and base images are reviewed.
- [ ] The [MIT license](../LICENSE) is still the one the owner wants, and the copyright line is correct.

## Reproducibility and claims

- [ ] A fresh clone works with the README quick start.
- [ ] `docs/verification.md` is updated for the released commit, including what was *not* tested.
- [ ] Simulated signatures, demo login and local-only limits are clearly labelled.
- [ ] No claim of affiliation, production readiness or invented metrics.
- [ ] Screenshots come from the browser test ([testing.md](testing.md#screenshots)) and show only synthetic data.

## Approval

- [ ] The owner has reviewed the intended visibility, license status and existing pull request discussions.
- [ ] Check the [latest CI run](https://github.com/erata/logistics-tender-demo/actions/workflows/ci.yml) on `main`. Review logs and artifacts for private data before changing visibility.

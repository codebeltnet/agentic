$version = minver -i -t v -v w
docker tag {REPO_SLUG}-docfx:$version jcr.codebelt.net/{SONARCLOUD_ORG}/{REPO_SLUG}-docfx:$version
docker push jcr.codebelt.net/{SONARCLOUD_ORG}/{REPO_SLUG}-docfx:$version

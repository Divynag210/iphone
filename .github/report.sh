#!/bin/bash
# Turns text from stdin into a note on the run's summary page. Logs are only visible to people
# who are signed in, notes to everyone.   Usage: report.sh "Title" < file
text=$(tail -c 3800 | perl -0pe 's/%/%25/g; s/\r//g; s/\n/%0A/g')
echo "::${2:-error} title=$1::$text"

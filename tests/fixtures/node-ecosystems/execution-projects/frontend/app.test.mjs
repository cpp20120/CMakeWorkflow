import { match } from 'node:assert/strict';
import test from 'node:test';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';

test('render a heading', () => match(renderToStaticMarkup(createElement('h1', null, 'Node workflow')), /<h1>Node workflow<\/h1>/));
